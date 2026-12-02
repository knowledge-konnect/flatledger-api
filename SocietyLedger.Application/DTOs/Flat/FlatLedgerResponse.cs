namespace SocietyLedger.Application.DTOs.Flat
{
    public class FlatLedgerResponse
    {
        public Guid FlatPublicId { get; set; }
        public string FlatNo { get; set; } = null!;
        public string? OwnerName { get; set; }
        public decimal OpeningBalance { get; set; }
        public decimal ClosingBalance { get; set; }
        public List<FlatLedgerEntryDto> Entries { get; set; } = new List<FlatLedgerEntryDto>();
        // Additive bill projection used by payment allocation UI. Entries remain
        // the original ledger contract for existing consumers.
        public List<FlatLedgerBillDto> Bills { get; set; } = new List<FlatLedgerBillDto>();
        public List<FlatLedgerOpeningBalanceDto> OpeningBalances { get; set; } = new List<FlatLedgerOpeningBalanceDto>();
        public decimal TotalOutstanding { get; set; }
        public decimal TotalAdvance { get; set; }
    }

    public class FlatLedgerOpeningBalanceDto
    {
        public Guid AdjustmentPublicId { get; set; }
        public string? Description { get; set; }
        public decimal RemainingAmount { get; set; }
    }

    public class FlatLedgerBillDto
    {
        public Guid BillPublicId { get; set; }
        public string Period { get; set; } = null!;
        public decimal Amount { get; set; }
        public decimal PaidAmount { get; set; }
        public decimal BalanceAmount { get; set; }
        public string StatusCode { get; set; } = null!;
    }
}
