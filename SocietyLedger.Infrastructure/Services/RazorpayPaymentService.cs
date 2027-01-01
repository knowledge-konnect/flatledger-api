using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;
using Razorpay.Api;
using SocietyLedger.Application.DTOs.Razorpay;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Domain.Entities;
using SocietyLedger.Domain.Exceptions;
using System.Security.Cryptography;
using System.Text;

namespace SocietyLedger.Infrastructure.Services
{
    public class RazorpayPaymentService : IRazorpayPaymentService
    {
        private readonly IPaymentRepository _paymentRepo;
        private readonly ISubscriptionService _subscriptionService;
        private readonly IPlanService _planService;
        private readonly IUserRepository _userRepo;
        private readonly ILogger<RazorpayPaymentService> _logger;
        private readonly string _keyId;
        private readonly string _keySecret;
        private readonly string _webhookSecret;
        private readonly ResiliencePipeline _razorpayRetry;

        // Razorpay orders expire after 15 minutes by default
        private static readonly TimeSpan OrderExpiry = TimeSpan.FromMinutes(15);

        public RazorpayPaymentService(
            IPaymentRepository paymentRepo,
            ISubscriptionService subscriptionService,
            IPlanService planService,
            IUserRepository userRepo,
            ILogger<RazorpayPaymentService> logger,
            IConfiguration config)
        {
            _paymentRepo = paymentRepo;
            _subscriptionService = subscriptionService;
            _planService = planService;
            _userRepo = userRepo;
            _logger = logger;
            _keyId = config["Razorpay:KeyId"] ?? throw new InvalidOperationException("Razorpay KeyId not configured");
            _keySecret = config["Razorpay:KeySecret"] ?? throw new InvalidOperationException("Razorpay KeySecret not configured");
            _webhookSecret = config["Razorpay:WebhookSecret"] ?? throw new InvalidOperationException("Razorpay WebhookSecret not configured");

            // Retry up to 3× with exponential back-off (1s → 2s → 4s) per attempt, each capped at 15 s.
            _razorpayRetry = new ResiliencePipelineBuilder()
                .AddRetry(new RetryStrategyOptions
                {
                    MaxRetryAttempts = 3,
                    Delay = TimeSpan.FromSeconds(1),
                    BackoffType = DelayBackoffType.Exponential,
                    ShouldHandle = new PredicateBuilder().Handle<Exception>(),
                    OnRetry = args =>
                    {
                        logger.LogWarning(
                            "Razorpay SDK transient failure (attempt {Attempt}/{Max}): {Error}",
                            args.AttemptNumber + 1, 3, args.Outcome.Exception?.Message);
                        return ValueTask.CompletedTask;
                    }
                })
                .AddTimeout(TimeSpan.FromSeconds(15))
                .Build();
        }

        /// <summary>
        /// Creates a Razorpay order for subscription payment. Amount is derived from the plan record, never from the client request.
        /// </summary>
        public async Task<CreateOrderResponse> CreateOrderAsync(long userId, Guid planId)
        {
            // Resolve authoritative price from the plan — never trust a client-supplied amount
            var plan = await _planService.GetPlanByIdAsync(planId);
            if (plan == null || plan.IsActive != true)
                throw new NotFoundException("Plan", planId.ToString());

            // Reuse a recent pending order to avoid duplicates (skip if expired)
            var user = await _userRepo.GetByIdAsync(userId);
            if (user == null)
                throw new NotFoundException("User", userId.ToString());

            await _subscriptionService.EnsurePlanFitsAsync(user.SocietyId, plan.MaxFlats);

            var existingPending = await _paymentRepo.GetPendingSubscriptionPaymentBySocietyIdAsync(user.SocietyId);
            if (existingPending != null
                && ParsePlanIdFromReference(existingPending.Reference) == planId
                && existingPending.Amount == plan.Price
                && existingPending.CreatedAt >= DateTime.UtcNow - OrderExpiry)
            {
                _logger.LogInformation("Reusing existing pending order {OrderId} for user {UserId}", existingPending.RazorpayOrderId, userId);
                return new CreateOrderResponse
                {
                    OrderId = existingPending.RazorpayOrderId!,
                    Amount = existingPending.Amount,
                    Currency = "INR",
                    KeyId = _keyId
                };
            }

            var client = new RazorpayClient(_keyId, _keySecret);
            var serverAmount = plan.Price;

            var options = new Dictionary<string, object>
            {
                { "amount", (int)(serverAmount * 100) },
                { "currency", "INR" },
                { "receipt", $"receipt_{userId}_{DateTime.UtcNow.Ticks}" }
            };

            // SDK call is synchronous — offload to avoid blocking a thread-pool thread; retried up to 3× on transient failures
            dynamic? order = null;
            await _razorpayRetry.ExecuteAsync(async ct =>
            {
                order = await Task.Run(() => client.Order.Create(options), ct);
            });
            // Explicit cast from dynamic to string — prevents dynamic dispatch errors on logger extension methods
            var razorpayOrderId = (string)order!["id"];

            var payment = new Domain.Entities.Payment
            {
                PublicId = Guid.NewGuid(),
                SocietyId = user.SocietyId,
                Amount = serverAmount,
                ModeCode = PaymentModeCodes.Razorpay,
                // Encode planId into Reference so it can be resolved without guessing at verification
                Reference = $"plan:{planId}|order:{razorpayOrderId}",
                CreatedAt = DateTime.UtcNow,
                RazorpayOrderId = razorpayOrderId,
                PaymentType = PaymentTypeCodes.Subscription
            };

            await _paymentRepo.AddAsync(payment);
            await _paymentRepo.SaveChangesAsync();

            _logger.LogInformation("Created Razorpay order {OrderId} for user {UserId}, plan {PlanId}, amount {Amount}",
                razorpayOrderId, userId, planId, serverAmount);

            return new CreateOrderResponse
            {
                OrderId = payment.RazorpayOrderId,
                Amount = payment.Amount,
                Currency = "INR",
                KeyId = _keyId
            };
        }

        public async Task<PaymentOrderResponse> GetOrderAsync(string orderId)
        {
            var payment = await _paymentRepo.GetByRazorpayOrderIdAsync(orderId)
                ?? throw new NotFoundException("Order", orderId);
            var plan = await _planService.GetPlanByIdAsync(ParsePlanIdFromReference(payment.Reference)
                ?? throw new NotFoundException("Order", orderId));

            return new PaymentOrderResponse
            {
                OrderId = orderId,
                Amount = payment.Amount,
                KeyId = _keyId,
                PlanName = plan!.Name,
                MaxFlats = plan.MaxFlats,
                DurationMonths = plan.DurationMonths,
                IsPaid = payment.RazorpayPaymentId != null
            };
        }

        /// <summary>
        /// Verifies payment signature and activates subscription. Uses constant-time comparison for security.
        /// </summary>
        public async Task<VerifyPaymentResponse> VerifyPaymentAsync(VerifyPaymentRequest request)
        {
            var payment = await _paymentRepo.GetByRazorpayOrderIdAsync(request.OrderId);
            if (payment == null)
            {
                _logger.LogWarning("VerifyPayment: order {OrderId} not found", request.OrderId);
                return new VerifyPaymentResponse { IsValid = false, Message = "Order not found" };
            }

            // Idempotency: already verified
            if (payment.RazorpayPaymentId != null)
            {
                _logger.LogInformation("VerifyPayment: order {OrderId} already verified", request.OrderId);
                return new VerifyPaymentResponse { IsValid = true, Message = "Payment already verified" };
            }

            // Fix #5: Use constant-time comparison to prevent timing attacks
            var expectedBytes = Encoding.UTF8.GetBytes(GenerateSignature(request.OrderId, request.PaymentId, _keySecret));
            var receivedBytes = Encoding.UTF8.GetBytes(request.Signature);
            var isSignatureValid = expectedBytes.Length == receivedBytes.Length
                                   && CryptographicOperations.FixedTimeEquals(expectedBytes, receivedBytes);

            if (!isSignatureValid)
            {
                // Fix #6: On failure, log only — never mutate DatePaid or store a forged signature
                _logger.LogWarning(
                    "VerifyPayment: invalid signature for order {OrderId}, paymentId {PaymentId}. Possible tampering attempt.",
                    request.OrderId, request.PaymentId);
                return new VerifyPaymentResponse { IsValid = false, Message = "Invalid signature" };
            }

            // Mark as verified — only reached after a valid signature
            await CompletePaymentAsync(payment, request.PaymentId, request.Signature);

            _logger.LogInformation("Payment verified and subscription activated for order {OrderId}, paymentId {PaymentId}",
                request.OrderId, request.PaymentId);

            return new VerifyPaymentResponse { IsValid = true, Message = "Payment verified and subscription activated" };
        }

        // Fix #3 & #4: Accept raw body + signature; verify before processing; idempotency guard
        /// <summary>
        /// Handles Razorpay payment events. Signature is verified server-side using X-Razorpay-Signature header.
        /// </summary>
        public async Task<WebhookProcessResult> ProcessWebhookAsync(string rawBody, string signature, WebhookPayload payload)
        {
            var expectedBytes = Encoding.UTF8.GetBytes(GenerateWebhookSignature(rawBody, _webhookSecret));
            var receivedBytes = Encoding.UTF8.GetBytes(signature);
            var isSignatureValid = expectedBytes.Length == receivedBytes.Length
                                   && CryptographicOperations.FixedTimeEquals(expectedBytes, receivedBytes);

            if (!isSignatureValid)
                return new WebhookProcessResult { Status = WebhookProcessStatus.InvalidSignature, Message = "Invalid webhook signature" };

            if (payload.Event != "payment.captured")
                return new WebhookProcessResult { Status = WebhookProcessStatus.Ignored, Message = "Unhandled event ignored" };

            var paymentId = payload.Payment?.Id ?? payload.Payload?.Payment?.Entity?.Id;
            var orderId = payload.Payment?.OrderId ?? payload.Payload?.Payment?.Entity?.OrderId;

            if (string.IsNullOrEmpty(paymentId) || string.IsNullOrEmpty(orderId))
                return new WebhookProcessResult { Status = WebhookProcessStatus.InvalidPayload, Message = "Missing paymentId or orderId" };

            var existingByPaymentId = await _paymentRepo.GetByRazorpayPaymentIdAsync(paymentId);
            if (existingByPaymentId != null)
                return new WebhookProcessResult { Status = WebhookProcessStatus.Duplicate, Message = "Payment already processed" };

            var payment = await _paymentRepo.GetByRazorpayOrderIdAsync(orderId);
            if (payment == null)
                return new WebhookProcessResult { Status = WebhookProcessStatus.OrderNotFound, Message = "Local order not found" };

            if (payment.RazorpayPaymentId != null)
                return new WebhookProcessResult { Status = WebhookProcessStatus.Duplicate, Message = "Order already processed" };

            await CompletePaymentAsync(payment, paymentId, signature: null);

            return new WebhookProcessResult { Status = WebhookProcessStatus.Processed, Message = "Webhook processed successfully" };
        }

        public async Task<RefundResponse> InitiateRefundAsync(RefundRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);

            var client = new RazorpayClient(_keyId, _keySecret);
            dynamic? refund = null;
            await _razorpayRetry.ExecuteAsync(async ct =>
            {
                refund = await Task.Run(() =>
                {
                    var options = new Dictionary<string, object>
                    {
                        ["amount"] = (int)(request.Amount * 100)
                    };
                    var payment = client.Payment.Fetch(request.PaymentId);
                    return payment.Refund(options);
                }, ct);
            });

            return new RefundResponse
            {
                RefundId = (string)refund!["id"],
                PaymentId = request.PaymentId,
                Amount = request.Amount,
                Status = (string)(refund["status"] ?? "processed")
            };
        }

        /// <summary>
        /// Marks the payment as paid and activates the plan in one transaction, so money is never
        /// recorded without the plan. The lock makes the app's verify call and the Razorpay webhook
        /// safe to arrive together: only the first one activates.
        /// </summary>
        private async Task CompletePaymentAsync(Domain.Entities.Payment payment, string razorpayPaymentId, string? signature)
        {
            var planId = ParsePlanIdFromReference(payment.Reference)
                ?? throw new InvalidOperationException($"Cannot resolve plan from payment reference '{payment.Reference}'");

            await _paymentRepo.ExecuteWithAdvisoryLockAsync(payment.SocietyId, async () =>
            {
                var current = await _paymentRepo.GetByRazorpayOrderIdAsync(payment.RazorpayOrderId!);
                if (current?.RazorpayPaymentId != null)
                    return;

                payment.RazorpayPaymentId = razorpayPaymentId;
                payment.RazorpaySignature = signature;
                payment.DatePaid = DateTime.UtcNow;
                payment.VerifiedAt = DateTime.UtcNow;
                await _paymentRepo.UpdateAsync(payment);
                await _paymentRepo.SaveChangesAsync();

                await _subscriptionService.ActivatePaidPlanAsync(payment.SocietyId, planId, payment.Amount, razorpayPaymentId);
            });
        }

        // Reference format: "plan:{guid}|order:{razorpayOrderId}"
        private static Guid? ParsePlanIdFromReference(string? reference)
        {
            if (string.IsNullOrEmpty(reference)) return null;
            var parts = reference.Split('|');
            foreach (var part in parts)
            {
                if (part.StartsWith("plan:", StringComparison.Ordinal) &&
                    Guid.TryParse(part["plan:".Length..], out var id))
                    return id;
            }
            return null;
        }

        // Fix #5: HMAC for payment signature (orderId|paymentId)
        private static string GenerateSignature(string orderId, string paymentId, string secret)
        {
            var data = $"{orderId}|{paymentId}";
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            return BytesToHex(hmac.ComputeHash(Encoding.UTF8.GetBytes(data)));
        }

        // Fix #3: HMAC for webhook signature (raw JSON body)
        private static string GenerateWebhookSignature(string rawBody, string secret)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            return BytesToHex(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawBody)));
        }

        private static string BytesToHex(byte[] bytes)
            => BitConverter.ToString(bytes).Replace("-", "").ToLower();
    }
}
