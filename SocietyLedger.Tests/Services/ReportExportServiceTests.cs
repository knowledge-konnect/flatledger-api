using ClosedXML.Excel;
using FluentAssertions;
using SocietyLedger.Application.DTOs.Reports;
using SocietyLedger.Infrastructure.Services;
using Xunit;

namespace SocietyLedger.Tests.Services;

public class ReportExportServiceTests
{
    private static readonly AccountsDto Accounts = new()
    {
        SocietyName = "Ramana Homes",
        StartDate = new DateTime(2026, 7, 10),
        OpeningFund = 5000m,
        Entries =
        [
            new() { Date = new DateTime(2026, 7, 12), Kind = MoneyEntryDto.Maintenance, Amount = 2000m, FlatNo = "101" },
            new() { Date = new DateTime(2026, 7, 20), Kind = MoneyEntryDto.Expense, Amount = 700m, Type = "Water" },
            new() { Date = new DateTime(2026, 8, 5), Kind = MoneyEntryDto.Maintenance, Amount = 1000m, FlatNo = "101" },
            new() { Date = new DateTime(2026, 8, 12), Kind = MoneyEntryDto.Income, Amount = 200m, FlatNo = "401", Type = "Parking Income" },
            new() { Date = new DateTime(2026, 8, 15), Kind = MoneyEntryDto.Expense, Amount = 1500m, Type = "Cleaning" },
        ],
        Bills =
        [
            new() { FlatNo = "101", Name = "Sarat", Period = "2026-08", Amount = 1000m, Paid = 1000m },
            new() { FlatNo = "401", Name = "Rajesh", Period = "2026-08", Amount = 1000m, Paid = 0m },
            new() { FlatNo = "401", Name = "Rajesh", Period = "", Amount = 300m, Paid = 0m },
        ],
    };

    private static readonly FlatDetailDto[] Flats =
    [
        new() { FlatNo = "401", OwnerName = "Rajesh", OpeningBalance = 300m, CurrentBill = 1000m, CurrentPaid = 0m, BalanceAmount = 1300m },
        new() { FlatNo = "101", OwnerName = "Sarat", CurrentBill = 1000m, CurrentPaid = 1000m, BalanceAmount = 0m },
    ];

    private static XLWorkbook Month() => Open(new ReportExportService().MonthFile(Accounts, Flats, new DateOnly(2026, 8, 1)));
    private static XLWorkbook Year() => Open(new ReportExportService().YearFile(Accounts, new DateOnly(2026, 4, 1)));
    private static XLWorkbook Open(byte[] file) => new(new MemoryStream(file));

    /// <summary>The number in this column of the row that starts with this text.</summary>
    private static double Amount(IXLWorksheet sheet, string row, int column) =>
        sheet.RowsUsed().First(r => r.Cell(1).GetString() == row).Cell(column).GetDouble();

    [Fact]
    public void BothFiles_HaveTwoSheets()
    {
        string[] sheets = ["Accounts", "Flats"];
        Month().Worksheets.Select(w => w.Name).Should().Equal(sheets);
        Year().Worksheets.Select(w => w.Name).Should().Equal(sheets);
    }

    [Fact]
    public void MonthAccounts_AddUp()
    {
        var sheet = Month().Worksheet("Accounts");
        Amount(sheet, "Money on 1 August", 4).Should().Be(6300);
        Amount(sheet, "Total received", 4).Should().Be(1200);
        Amount(sheet, "Total spent", 4).Should().Be(1500);
        Amount(sheet, "Money left on 31 August", 4).Should().Be(6000);
    }

    [Fact]
    public void MonthFlats_ShowWhoPaid()
    {
        var sheet = Month().Worksheet("Flats");
        sheet.Cell(3, 1).GetString().Should().Be("1 of 2 flats paid. ₹1,300 still to pay.");
        sheet.Cell(5, 1).GetString().Should().Be("101");
        sheet.Cell(5, 8).GetString().Should().Be("Paid");
        sheet.Cell(6, 8).GetString().Should().Be("Not paid");
    }

    [Fact]
    public void YearAccounts_StartWithTheSocietyAndEachMonthFollowsTheOneBefore()
    {
        var sheet = Year().Worksheet("Accounts");
        sheet.Cell(5, 1).GetString().Should().Be("July 2026");
        Amount(sheet, "August 2026", 2).Should().Be(Amount(sheet, "July 2026", 6));
        Amount(sheet, "August 2026", 6).Should().Be(6000);
    }

    [Fact]
    public void YearFlats_CountOldBalance()
    {
        var sheet = Year().Worksheet("Flats");
        var last = sheet.Row(4).LastCellUsed()!.Address.ColumnNumber;
        Amount(sheet, "401", last).Should().Be(1300);
        Amount(sheet, "Total", last).Should().Be(1300);
    }
}
