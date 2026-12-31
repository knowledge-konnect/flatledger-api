namespace SocietyLedger.Application.DTOs.Subscription
{
    public class SubscriptionStatusResponse
    {
        public string Status { get; set; } = null!;
        public int? TrialDaysRemaining { get; set; }
        public DateTime? TrialEndDate { get; set; }
        public DateTime? CurrentPeriodEnd { get; set; }

        /// <summary>False when the trial or plan has ended: the accounts can be seen but not changed.</summary>
        public bool AccessAllowed { get; set; }
        public string? PlanName { get; set; }
        public decimal? MonthlyAmount { get; set; }
        public int? DurationMonths { get; set; }
        public string? Currency { get; set; }
    }
}
