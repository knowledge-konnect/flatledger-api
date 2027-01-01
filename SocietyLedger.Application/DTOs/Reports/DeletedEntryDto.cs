namespace SocietyLedger.Application.DTOs.Reports
{
    /// <summary>A payment, income or expense that was deleted and no longer counts in the balance.</summary>
    public class DeletedEntryDto
    {
        /// <summary>"in" for money received, "out" for an expense.</summary>
        public string Direction { get; set; } = null!;
        public DateTime Date { get; set; }
        public decimal Amount { get; set; }
        /// <summary>Flat number. Empty for an expense or income that is not from a flat.</summary>
        public string? FlatNo { get; set; }
        /// <summary>Category code, such as maintenance, lift_usage_charges or water.</summary>
        public string Category { get; set; } = null!;
        /// <summary>Name of the expense category. Empty for money received.</summary>
        public string? CategoryName { get; set; }
        public string? Notes { get; set; }
        public DateTime? DeletedAt { get; set; }
        /// <summary>Empty when it was deleted before this was recorded.</summary>
        public string? DeletedByName { get; set; }
    }
}
