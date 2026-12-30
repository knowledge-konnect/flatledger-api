namespace SocietyLedger.Application.DTOs.Billing
{
    /// <summary>Corrects one bill. Amount 0 cancels it.</summary>
    public record CorrectBillRequest(decimal Amount, string Reason);
}
