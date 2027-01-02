using SocietyLedger.Application.DTOs.Reports;

namespace SocietyLedger.Application.Interfaces.Services
{
    /// <summary>Makes the Excel files. Each has three sheets: Summary, Payments and Expenses.</summary>
    public interface IReportExportService
    {
        byte[] MonthFile(AccountsDto accounts, IReadOnlyList<FlatDetailDto> flats, DateOnly month);
        byte[] YearFile(AccountsDto accounts, DateOnly firstMonth);
    }
}
