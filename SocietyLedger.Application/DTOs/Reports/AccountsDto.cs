namespace SocietyLedger.Application.DTOs.Reports
{
    /// <summary>All money of a society up to a day, for the Excel files. Every total there is added up from these entries.</summary>
    public class AccountsDto
    {
        public string SocietyName { get; set; } = string.Empty;
        public DateTime StartDate { get; set; }
        public decimal OpeningFund { get; set; }
        public List<MoneyEntryDto> Entries { get; set; } = [];
        public List<FlatBillDto> Bills { get; set; } = [];
    }

    public class MoneyEntryDto
    {
        public const string Maintenance = "maintenance";
        public const string Income = "income";
        public const string Expense = "expense";

        public DateTime Date { get; set; }
        public string Kind { get; set; } = null!;
        public decimal Amount { get; set; }
        public decimal PaidAhead { get; set; } // part of a maintenance payment that no bill has used yet
        public string? FlatNo { get; set; }
        public string? Type { get; set; } // Electricity, Parking Income
        public string? Note { get; set; }
    }

    public class FlatBillDto
    {
        public string FlatNo { get; set; } = null!;
        public string? Name { get; set; }
        public string Period { get; set; } = null!;
        public decimal Amount { get; set; }
        public decimal Paid { get; set; }
        public DateTime? PaidOn { get; set; } // the last payment for it
    }
}
