namespace SocietyLedger.Application.DTOs.Billing
{
    public record GenerateBillsResponse(
        string Period,
        int BillsCreated,
        List<string>? Warnings = null,
        int ActiveFlatCount = 0,
        int ExistingBillCount = 0,
        int FailedBillCount = 0,
        decimal TotalBilledAmount = 0m,
        IReadOnlyList<long>? MissingFlatIds = null
    );
}
