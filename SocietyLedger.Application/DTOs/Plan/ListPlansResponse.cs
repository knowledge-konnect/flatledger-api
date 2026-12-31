namespace SocietyLedger.Application.DTOs.Plan
{
    public class ListPlansResponse
    {
        public List<PlanResponse> Plans { get; set; } = new();
        /// <summary>Free trial for a society that signs up now.</summary>
        public int TrialDays { get; set; }
    }
}
