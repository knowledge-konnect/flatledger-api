namespace SocietyLedger.Application.DTOs.MaintenancePayment
{
    /// <summary>One month of maintenance: the totals, and where every flat stands.</summary>
    public record MaintenanceMonthResponse(
        string SocietyName,
        string Period,
        string? EarlierPeriod,
        string? LaterPeriod,
        decimal Billed,
        decimal Received,
        IReadOnlyList<MaintenanceMonthFlat> Flats
    );

    public record MaintenanceMonthFlat
    {
        public Guid FlatPublicId { get; init; }
        public string FlatNo { get; init; } = string.Empty;
        public string? OwnerName { get; init; }
        public string? ContactMobile { get; init; }
        public string? TenantName { get; init; }
        public string? TenantMobile { get; init; }

        /// <summary>This month's bill, and how much of it is paid.</summary>
        public decimal Billed { get; init; }
        public decimal Paid { get; init; }

        /// <summary>Owed from before this month.</summary>
        public decimal OldDues { get; init; }

        /// <summary>Everything owed up to this month: old dues + rest of the bill − unused advance. Below 0 is an advance.</summary>
        public decimal ToPay { get; init; }

        /// <summary>"paid" means nothing is owed up to this month, old dues included.</summary>
        public string Status => ToPay <= 0 ? "paid" : Paid > 0 ? "partPaid" : "due";

        /// <summary>The last payment made in this month or for this month's bill.</summary>
        public Guid? LastReceiptId { get; init; }
        public DateTime? LastPaidOn { get; init; }
    }

    /// <summary>Everything needed to show or share one receipt.</summary>
    public record ReceiptResponse
    {
        public Guid ReceiptId { get; init; }
        public string? Category { get; init; }
        public string? SocietyName { get; init; }
        /// <summary>Flat details are empty for society-level income.</summary>
        public Guid? FlatPublicId { get; init; }
        public string? FlatNo { get; init; }
        public string? OwnerName { get; init; }
        public string? ContactMobile { get; init; }
        public string? TenantName { get; init; }
        public string? TenantMobile { get; init; }
        public DateTime PaymentDate { get; init; }
        public string? PaymentModeCode { get; init; }
        public string? PaymentModeName { get; init; }
        public string? ReferenceNumber { get; init; }
        public string? RecordedByName { get; init; }

        /// <summary>Amount = OldDues + Bills + Advance, except for other income, which is not split.</summary>
        public decimal Amount { get; init; }
        public decimal OldDues { get; init; }
        public IReadOnlyList<ReceiptBill> Bills { get; init; } = [];
        public decimal Advance { get; init; }

        /// <summary>What the flat still owed after this payment. Null for other income.</summary>
        public decimal? StillToPay { get; init; }
    }

    public record ReceiptBill(string Period, decimal Amount);
}
