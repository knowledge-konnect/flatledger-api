using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using SocietyLedger.Application.DTOs.Subscription;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Domain.Entities;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Infrastructure.Persistence.Contexts;
using SocietyLedger.Infrastructure.Persistence.Entities;

namespace SocietyLedger.Infrastructure.Services
{
    public class SubscriptionService : ISubscriptionService
    {
        private const int TrialDays = 30;
        // Launch offer: the first societies get a longer trial.
        private const int LaunchTrialDays = 90;
        private const int LaunchSocieties = 50;

        private readonly ISubscriptionRepository _subscriptionRepo;
        private readonly IPlanRepository _planRepo;
        private readonly IInvoiceRepository _invoiceRepo;
        private readonly ISubscriptionEventRepository _eventRepo;
        private readonly ISocietyRepository _societyRepo;
        private readonly ILogger<SubscriptionService> _logger;
        private readonly IMemoryCache _cache;
        private readonly AppDbContext _dbContext;

        public SubscriptionService(
            ISubscriptionRepository subscriptionRepo,
            IPlanRepository planRepo,
            IInvoiceRepository invoiceRepo,
            ISubscriptionEventRepository eventRepo,
            ISocietyRepository societyRepo,
            AppDbContext dbContext,
            IMemoryCache cache,
            ILogger<SubscriptionService> logger)
        {
            _subscriptionRepo = subscriptionRepo;
            _planRepo = planRepo;
            _invoiceRepo = invoiceRepo;
            _eventRepo = eventRepo;
            _societyRepo = societyRepo;
            _dbContext = dbContext;
            _cache = cache;
            _logger = logger;
        }

        /// <summary>
        /// Returns the subscription status for a user, including trial days remaining and access allowed.
        /// </summary>
        public async Task<SubscriptionStatusResponse> GetSubscriptionStatusAsync(long userId)
        {
            // A subscription belongs to the society, so every member sees the same status.
            var subscription = await _subscriptionRepo.GetBySocietyIdAsync(await GetSocietyIdAsync(userId));

            if (subscription == null)
            {
                return new SubscriptionStatusResponse
                {
                    Status = "none",
                    AccessAllowed = false
                };
            }

            var now = DateTime.UtcNow;
            var accessAllowed = false;
            int? trialDaysRemaining = null;

            if (subscription.Status == SubscriptionStatusCodes.Trial)
            {
                if (subscription.TrialEnd > now)
                {
                    accessAllowed = true;
                    trialDaysRemaining = (subscription.TrialEnd - now)?.Days;
                }
                else
                {
                    accessAllowed = false; // Trial expired
                }
            }
            else if (subscription.Status == SubscriptionStatusCodes.Active)
            {
                accessAllowed = true;
            }
            else if (subscription.Status == SubscriptionStatusCodes.Cancelled)
            {
                // Allow access until period end if cancelled
                accessAllowed = subscription.CurrentPeriodEnd > now;
            }

            return new SubscriptionStatusResponse
            {
                Status = subscription.Status,
                TrialDaysRemaining = trialDaysRemaining,
                TrialEndDate = subscription.TrialEnd,
                AccessAllowed = accessAllowed,
                PlanName = subscription.Plan?.Name,
                MonthlyAmount = subscription.Plan?.Price,
                DurationMonths = subscription.Plan?.DurationMonths,
                Currency = subscription.Plan?.Currency ?? "INR"
            };
        }

        /// <summary>
        /// Activates a plan for a society after its payment is confirmed. If the society still has
        /// paid time left, the new period starts when that ends, so paying early loses nothing.
        /// The caller must run this in the same transaction that marks the payment as paid.
        /// </summary>
        public async Task ActivatePaidPlanAsync(long societyId, Guid planId, decimal amount, string paymentReference)
        {
            var plan = await _planRepo.GetByIdAsync(planId)
                ?? throw new NotFoundException("Plan", planId.ToString());

            var now = DateTime.UtcNow;
            var existing = await _subscriptionRepo.GetBySocietyIdAsync(societyId);
            var paidUntil = existing?.CurrentPeriodEnd;
            var periodStart = paidUntil > now ? paidUntil.Value : now;

            var subscription = existing ?? new Subscription
            {
                Id = Guid.NewGuid(),
                UserId = await _dbContext.users
                    .Where(u => u.society_id == societyId && !u.is_deleted && u.role.code == RoleCodes.SocietyAdmin)
                    .OrderBy(u => u.id)
                    .Select(u => u.id)
                    .FirstAsync(),
                CreatedAt = now
            };

            var oldStatus = existing?.Status;
            subscription.Status = SubscriptionStatusCodes.Active;
            subscription.PlanId = plan.Id;
            subscription.Plan = null;
            subscription.SubscribedAmount = amount;
            subscription.Currency = plan.Currency;
            // Keep the original start while extending a running plan.
            subscription.CurrentPeriodStart = periodStart > now ? existing!.CurrentPeriodStart : now;
            subscription.CurrentPeriodEnd = periodStart.AddMonths(plan.DurationMonths);
            subscription.CancelledAt = null;
            subscription.UpdatedAt = now;

            if (existing == null)
                await _subscriptionRepo.CreateAsync(subscription);
            else
                await _subscriptionRepo.UpdateAsync(subscription);

            await _invoiceRepo.CreateAsync(new Invoice
            {
                Id = Guid.NewGuid(),
                UserId = subscription.UserId,
                SubscriptionId = subscription.Id,
                InvoiceType = PaymentTypeCodes.Subscription,
                Amount = amount,
                TotalAmount = amount,
                Currency = plan.Currency,
                Status = InvoiceStatusCodes.Paid,
                PeriodStart = DateOnly.FromDateTime(periodStart),
                PeriodEnd = DateOnly.FromDateTime(subscription.CurrentPeriodEnd.Value),
                DueDate = DateOnly.FromDateTime(now),
                PaidDate = now,
                PaymentMethod = PaymentModeCodes.Razorpay,
                PaymentReference = paymentReference,
                Description = $"Subscription to {plan.Name} plan"
            });

            await _eventRepo.CreateAsync(new SubscriptionEvent
            {
                Id = Guid.NewGuid(),
                UserId = subscription.UserId,
                SubscriptionId = subscription.Id,
                EventType = "subscribed",
                OldStatus = oldStatus,
                NewStatus = SubscriptionStatusCodes.Active,
                Amount = amount,
                Metadata = $"{{\"plan_id\":\"{plan.Id}\"}}"
            });

            _logger.LogInformation("Society {SocietyId} activated plan {PlanId} until {PeriodEnd}",
                societyId, plan.Id, subscription.CurrentPeriodEnd);
        }

        /// <summary>
        /// Cancels a subscription, allows cancellation of both Active and Trial subscriptions.
        /// </summary>
        public async Task CancelSubscriptionAsync(long userId, CancelSubscriptionRequest request)
        {
            var subscription = await _subscriptionRepo.GetBySocietyIdAsync(await GetSocietyIdAsync(userId));
            if (subscription == null)
                throw new NotFoundException("Subscription", userId.ToString());

            // #8 — Allow cancellation of both Active and Trial subscriptions.
            if (subscription.Status != SubscriptionStatusCodes.Active
                && subscription.Status != SubscriptionStatusCodes.Trial)
                throw new ConflictException("Only active or trial subscriptions can be cancelled.");

            var now = DateTime.UtcNow;
            var oldStatus = subscription.Status;
            subscription.Status = SubscriptionStatusCodes.Cancelled;
            subscription.CancelledAt = now;
            subscription.UpdatedAt = now;

            await _subscriptionRepo.UpdateAsync(subscription);

            // Create subscription event
            await _eventRepo.CreateAsync(new SubscriptionEvent
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                SubscriptionId = subscription.Id,
                EventType = "cancelled",
                OldStatus = oldStatus,
                NewStatus = SubscriptionStatusCodes.Cancelled,
                Metadata = $"{{\"reason\":\"{request.Reason}\",\"cancel_immediately\":{request.CancelImmediately.ToString().ToLower()}}}"
            });

            _logger.LogInformation("User {UserId} cancelled subscription", userId);
        }

        /// <summary>
        /// Creates a free trial for the user's society. Does nothing if the society already
        /// has, or ever had, a subscription — each society gets one trial.
        /// </summary>
        public async Task CreateTrialSubscriptionAsync(long userId, Guid? selectedPlanId = null)
        {
            var societyId = await _societyRepo.GetSocietyIdByUserIdAsync(userId);
            if (!societyId.HasValue)
                return;

            var existingSubscription = await _subscriptionRepo.GetBySocietyIdAsync(societyId.Value);
            if (existingSubscription != null)
                return; // Already has a subscription

            var plans = (await _planRepo.GetActivePlansAsync()).ToList();
            var defaultPlan = selectedPlanId.HasValue
                ? plans.FirstOrDefault(p => p.Id == selectedPlanId.Value)
                : plans
                    .Where(p => p.DurationMonths == 1)
                    .OrderBy(p => p.Name.Contains("Basic", StringComparison.OrdinalIgnoreCase) ? 0
                        : p.Name.Contains("Free", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                    .ThenBy(p => p.Name)
                    .FirstOrDefault()
                  ?? plans.OrderBy(p => p.Name).FirstOrDefault();

            if (defaultPlan == null)
                throw new NotFoundException("Active plan", selectedPlanId?.ToString() ?? "default trial plan");

            var now = DateTime.UtcNow;
            var trialDays = await GetTrialDaysAsync();
            var trialEnd = now.AddDays(trialDays);

            var subscription = new Subscription
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                PlanId = defaultPlan.Id,
                Status = SubscriptionStatusCodes.Trial,
                SubscribedAmount = 0,
                Currency = defaultPlan.Currency,
                TrialStart = now,
                TrialEnd = trialEnd,
                CreatedAt = now,
                UpdatedAt = now
            };

            await _subscriptionRepo.CreateAsync(subscription);

            // Create subscription event
            await _eventRepo.CreateAsync(new SubscriptionEvent
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                SubscriptionId = subscription.Id,
                EventType = "trial_started",
                NewStatus = SubscriptionStatusCodes.Trial,
                Metadata = $"{{\"trial_days\":{trialDays}}}"
            });

            _logger.LogInformation("Created trial subscription for user {UserId}", userId);
        }

        public async Task<int> GetTrialDaysAsync()
            => await _subscriptionRepo.CountAsync() < LaunchSocieties ? LaunchTrialDays : TrialDays;

        public async Task EnsurePlanFitsAsync(long societyId, int maxFlats)
        {
            var flats = await _societyRepo.CountActiveFlatsBySocietyAsync(societyId);
            if (flats > maxFlats)
                throw new ConflictException($"Your society has {flats} flats and this plan allows up to {maxFlats}. Please choose a bigger plan.");
        }

        private async Task<long> GetSocietyIdAsync(long userId)
            => await _societyRepo.GetSocietyIdByUserIdAsync(userId)
               ?? throw new NotFoundException("Society", $"user {userId}");

        public async Task<(bool valid, string? message)> ValidateSubscriptionAsync(long userId)
        {
            var societyId = await _societyRepo.GetSocietyIdByUserIdAsync(userId);
            if (!societyId.HasValue)
                return (false, "Society not found.");

            var subscription = await _subscriptionRepo.GetBySocietyIdAsync(societyId.Value);
            if (subscription == null)
                return (false, "No active subscription found.");

            var now = DateTime.UtcNow;
            if (subscription.Status == SubscriptionStatusCodes.Active)
            {
                if (!subscription.CurrentPeriodEnd.HasValue || subscription.CurrentPeriodEnd.Value >= now)
                    return (true, null);

                subscription.Status = SubscriptionStatusCodes.Expired;
                subscription.UpdatedAt = now;
                await _subscriptionRepo.UpdateAsync(subscription);
                return (false, "Subscription has expired.");
            }

            if (subscription.Status == SubscriptionStatusCodes.Trial)
            {
                if (subscription.TrialEnd.HasValue && subscription.TrialEnd.Value >= now)
                    return (true, null);

                return (false, "Trial subscription has expired.");
            }

            if (subscription.Status == SubscriptionStatusCodes.Cancelled
                && subscription.CurrentPeriodEnd.HasValue
                && subscription.CurrentPeriodEnd.Value >= now)
                return (true, null);

            return (false, "Subscription is not active.");
        }

        public async Task<(bool allowed, string? message)> CanAddFlatsAsync(long userId, int countToAdd)
        {
            var (valid, message) = await ValidateSubscriptionAsync(userId);
            if (!valid)
                return (false, message);

            var societyId = await _societyRepo.GetSocietyIdByUserIdAsync(userId);
            if (!societyId.HasValue)
                return (false, "Society not found.");

            var subscription = await _subscriptionRepo.GetBySocietyIdAsync(societyId.Value);
            var maxFlats = subscription?.Plan?.MaxFlats;
            if (!maxFlats.HasValue)
                return (true, null);

            // The trial is for every size, so it allows as many flats as the biggest plan.
            if (subscription!.Status == SubscriptionStatusCodes.Trial)
                maxFlats = (await _planRepo.GetActivePlansAsync()).Select(p => p.MaxFlats).Append(maxFlats.Value).Max();

            var currentCount = await _societyRepo.CountActiveFlatsBySocietyAsync(societyId.Value);
            if (currentCount + countToAdd > maxFlats.Value)
                return (false, $"Your plan allows up to {maxFlats.Value} flats. For more, please contact us.");

            return (true, null);
        }
    }
}
