namespace SocietyLedger.Application.DTOs.Razorpay
{
    public enum WebhookProcessStatus
    {
        Processed,
        Ignored,
        Duplicate,
        InvalidSignature,
        InvalidPayload,
        OrderNotFound
    }

    public class WebhookProcessResult
    {
        public WebhookProcessStatus Status { get; set; }
        public string Message { get; set; } = null!;
    }

    public class CreateOrderRequest
    {
        /// <summary>
        /// The plan the user is subscribing to. Amount is resolved server-side from this ID.
        /// </summary>
        public Guid PlanId { get; set; }
    }

    public class CreateOrderResponse
    {
        public string OrderId { get; set; } = null!;
        public decimal Amount { get; set; }
        public string Currency { get; set; } = "INR";
        public string KeyId { get; set; } = null!;
    }

    public class PaymentOrderResponse : CreateOrderResponse
    {
        public string PlanName { get; set; } = null!;
        public int MaxFlats { get; set; }
        public int DurationMonths { get; set; }
        /// <summary>True when the order is paid and the plan is active.</summary>
        public bool IsPaid { get; set; }
    }

    public class VerifyPaymentRequest
    {
        public string OrderId { get; set; } = null!;
        public string PaymentId { get; set; } = null!;
        public string Signature { get; set; } = null!;
    }

    public class VerifyPaymentResponse
    {
        public bool IsValid { get; set; }
        public string Message { get; set; } = null!;
    }

    public class WebhookPayload
    {
        public string Event { get; set; } = null!;
        // Supports both a legacy flat payload and Razorpay's nested payload.entity shape.
        public PaymentEntity? Payment { get; set; }
        public WebhookPayloadContainer? Payload { get; set; }
    }

    public class WebhookPayloadContainer
    {
        public WebhookPaymentEnvelope? Payment { get; set; }
    }

    public class WebhookPaymentEnvelope
    {
        public PaymentEntity? Entity { get; set; }
    }

    public class PaymentEntity
    {
        public string Id { get; set; } = null!;
        [System.Text.Json.Serialization.JsonPropertyName("order_id")] // Razorpay's field name
        public string OrderId { get; set; } = null!;
        public decimal Amount { get; set; }
        public string Currency { get; set; } = null!;
        public string Status { get; set; } = null!;
    }

    public class RefundRequest
    {
        public string PaymentId { get; set; } = null!;
        public decimal Amount { get; set; }
    }

    public class RefundResponse
    {
        public string RefundId { get; set; } = null!;
        public string PaymentId { get; set; } = null!;
        public decimal Amount { get; set; }
        public string Status { get; set; } = null!;
    }
}