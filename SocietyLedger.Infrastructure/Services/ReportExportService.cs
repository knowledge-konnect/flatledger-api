using System.Globalization;
using ClosedXML.Excel;
using SocietyLedger.Application.DTOs.Billing;
using SocietyLedger.Application.DTOs.Reports;
using SocietyLedger.Application.Interfaces.Services;

namespace SocietyLedger.Infrastructure.Services
{
    /// <summary>
    /// The Excel files, in the words of the app. Amounts are plain values, not formulas,
    /// because WhatsApp and other phone previews do not work out formulas.
    /// </summary>
    public class ReportExportService : IReportExportService
    {
        private static readonly XLColor DeepGreen = XLColor.FromHtml("#064E3B");
        private static readonly XLColor Mint = XLColor.FromHtml("#D1FAE5");
        private static readonly XLColor LightMint = XLColor.FromHtml("#ECFDF5");
        private static readonly XLColor Gold = XLColor.FromHtml("#FBBF24");
        private static readonly XLColor LightGold = XLColor.FromHtml("#FEF3C7");
        private static readonly XLColor Red = XLColor.FromHtml("#B91C1C");
        private static readonly XLColor Grey = XLColor.FromHtml("#475569");
        private static readonly XLColor Line = XLColor.FromHtml("#E2E8F0");

        private const int FirstRow = 4;

        public byte[] MonthFile(AccountsDto accounts, IReadOnlyList<FlatDetailDto> flats, DateOnly month)
        {
            var title = MonthYear(month);
            var entries = accounts.Entries.Where(e => IsIn(e, month)).ToList();
            var maintenance = Sum(entries, MoneyEntryDto.Maintenance);
            var income = Sum(entries, MoneyEntryDto.Income);
            var spent = Sum(entries, MoneyEntryDto.Expense);
            var start = MoneyBefore(accounts, month);
            var lastDay = month.AddMonths(1).AddDays(-1);

            using var workbook = new XLWorkbook();

            var ws = NewSheet(workbook, "Summary", accounts.SocietyName, title, [34, 16]);
            var row = Heading(ws, FirstRow, 2, "Money");
            row = NameAndAmount(ws, row, "Money at the start", start);
            row = NameAndAmount(ws, row, "+ Maintenance received", maintenance);
            row = NameAndAmount(ws, row, "+ Other income", income);
            row = NameAndAmount(ws, row, "− Spent", spent);
            var left = lastDay < BillingPeriodPolicy.Today() ? $"Money left on {Day(lastDay)}" : "Money left today";
            NameAndAmount(ws, row, left, start + maintenance + income - spent);
            Style(ws.Range(row, 1, row, 2), Gold, bold: true);
            row = Heading(ws, row + 2, 2, "Flats");
            Text(ws, row, 1, "Paid");
            Text(ws, row, 2, $"{flats.Count(f => f.BalanceAmount <= 0)} of {flats.Count}", XLAlignmentHorizontalValues.Right);
            row = NameAndAmount(ws, row + 1, "Still to pay", flats.Where(f => f.BalanceAmount > 0).Sum(f => f.BalanceAmount));
            SpentOn(ws, row + 1, 2, entries);

            ws = NewSheet(workbook, "Payments", accounts.SocietyName, $"Who paid for {title}", [10, 20, 13, 13, 13, 13, 12], landscape: true);
            row = TableHeader(ws, FirstRow, ["Flat", "Name", "Old balance", $"{month.ToString("MMMM", CultureInfo.InvariantCulture)} bill", "Paid", "Still to pay", ""]);
            ws.SheetView.FreezeRows(FirstRow);
            foreach (var flat in flats.OrderBy(f => f.FlatNo, FlatOrder.Instance))
            {
                FlatAndName(ws, row, flat.FlatNo, flat.OwnerName ?? flat.TenantName);
                Money(ws, row, 3, flat.OpeningBalance);
                Money(ws, row, 4, flat.CurrentBill);
                Money(ws, row, 5, flat.CurrentPaid);
                Money(ws, row, 6, flat.BalanceAmount, bold: true);
                var (word, colour) = flat.BalanceAmount <= 0 ? ("Paid", Gold) : flat.CurrentPaid > 0 ? ("Part paid", LightGold) : ("Not paid", null);
                Text(ws, row, 7, word, XLAlignmentHorizontalValues.Center);
                if (colour != null) ws.Cell(row, 7).Style.Fill.BackgroundColor = colour;
                else ws.Cell(row, 7).Style.Font.FontColor = Red;
                row++;
            }
            row = Total(ws, row, 7, (3, flats.Sum(f => f.OpeningBalance)), (4, flats.Sum(f => f.CurrentBill)), (5, flats.Sum(f => f.CurrentPaid)), (6, flats.Sum(f => f.BalanceAmount)));
            Note(ws, row, 7, $"Paid is what was paid for the {month.ToString("MMMM", CultureInfo.InvariantCulture)} bill, on any date. Summary shows all money received in {title}.");
            OtherIncome(ws, row + 2, 7, entries);

            ExpensesSheet(workbook, accounts.SocietyName, $"Spent in {title}", entries);
            return Save(workbook);
        }

        public byte[] YearFile(AccountsDto accounts, DateOnly firstMonth)
        {
            var title = $"{MonthYear(firstMonth)} to {MonthYear(firstMonth.AddMonths(11))}";
            var today = BillingPeriodPolicy.Today();
            var accountsFrom = DateOnly.FromDateTime(accounts.StartDate);
            // Only months that have accounts: not before the society started, and not after today
            var months = Enumerable.Range(0, 12).Select(firstMonth.AddMonths)
                .Where(m => m <= today && m.AddMonths(1) > accountsFrom).ToList();
            var entries = accounts.Entries.Where(e => months.Any(m => IsIn(e, m))).ToList();

            using var workbook = new XLWorkbook();

            var ws = NewSheet(workbook, "Summary", accounts.SocietyName, title, [18, 15, 15, 15, 15, 15], landscape: true);
            var row = TableHeader(ws, FirstRow, ["Month", "At the start", "Maintenance", "Other income", "Spent", "Left"], textColumns: 1);
            ws.SheetView.FreezeRows(FirstRow);
            var start = months.Count > 0 ? MoneyBefore(accounts, months[0]) : accounts.OpeningFund;
            var left = start;
            foreach (var month in months)
            {
                var own = entries.Where(e => IsIn(e, month)).ToList();
                decimal maintenance = Sum(own, MoneyEntryDto.Maintenance), income = Sum(own, MoneyEntryDto.Income), spent = Sum(own, MoneyEntryDto.Expense);
                Text(ws, row, 1, MonthYear(month));
                Money(ws, row, 2, left);
                Money(ws, row, 3, maintenance);
                Money(ws, row, 4, income);
                Money(ws, row, 5, spent);
                left += maintenance + income - spent;
                Money(ws, row, 6, left, bold: true);
                row++;
            }
            row = Total(ws, row, 6, (2, start), (3, Sum(entries, MoneyEntryDto.Maintenance)), (4, Sum(entries, MoneyEntryDto.Income)), (5, Sum(entries, MoneyEntryDto.Expense)), (6, left));
            SpentOn(ws, row + 1, 2, entries);

            var width = months.Count + 5;
            ws = NewSheet(workbook, "Payments", accounts.SocietyName, $"Maintenance paid, {title}", [10, 18, .. months.Select(_ => 13d), 13, 13, 13], landscape: true);
            row = TableHeader(ws, FirstRow, ["Flat", "Name", .. months.Select(m => m.ToString("MMM yy", CultureInfo.InvariantCulture)), "Paid", "Old balance", "Still to pay"]);
            ws.SheetView.Freeze(FirstRow, 2);
            var periods = months.Select(m => m.ToString("yyyy-MM", CultureInfo.InvariantCulture)).ToList();
            var bills = accounts.Bills.Where(b => periods.Contains(b.Period)).ToList();
            var older = accounts.Bills.Where(b => string.CompareOrdinal(b.Period, firstMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture)) < 0).ToList();
            foreach (var flat in bills.Concat(older.Where(b => b.Amount != b.Paid)).GroupBy(b => (b.FlatNo, b.Name)).OrderBy(g => g.Key.FlatNo, FlatOrder.Instance))
            {
                FlatAndName(ws, row, flat.Key.FlatNo, flat.Key.Name);
                for (var i = 0; i < periods.Count; i++)
                {
                    var bill = flat.FirstOrDefault(b => b.Period == periods[i]);
                    if (bill == null)
                    {
                        Text(ws, row, 3 + i, "");
                        continue;
                    }
                    Money(ws, row, 3 + i, bill.Paid);
                    if (bill.Paid >= bill.Amount) ws.Cell(row, 3 + i).Style.Fill.BackgroundColor = LightGold;
                    else ws.Cell(row, 3 + i).Style.Font.FontColor = Red;
                }
                Money(ws, row, width - 2, flat.Where(bills.Contains).Sum(b => b.Paid), bold: true);
                Money(ws, row, width - 1, flat.Where(older.Contains).Sum(b => b.Amount - b.Paid));
                Money(ws, row, width, flat.Sum(b => b.Amount - b.Paid), bold: true);
                row++;
            }
            row = Total(ws, row, width,
                [.. periods.Select((p, i) => (3 + i, bills.Where(b => b.Period == p).Sum(b => b.Paid))), (width - 2, bills.Sum(b => b.Paid)), (width - 1, older.Sum(b => b.Amount - b.Paid)), (width, bills.Concat(older).Sum(b => b.Amount - b.Paid))]);
            Note(ws, row, width, "Yellow is fully paid. Red is not paid or only part paid. Each amount is for the bill of that month, paid on any date.");
            OtherIncome(ws, row + 2, width, entries);

            ExpensesSheet(workbook, accounts.SocietyName, $"Spent, {title}", entries);
            return Save(workbook);
        }

        // ── Parts that both files share ──────────────────────────────────────

        private static void ExpensesSheet(XLWorkbook workbook, string society, string title, List<MoneyEntryDto> entries)
        {
            var ws = NewSheet(workbook, "Expenses", society, title, [14, 20, 34, 14]);
            var row = TableHeader(ws, FirstRow, ["Date", "For", "Note", "Amount"], textColumns: 3);
            ws.SheetView.FreezeRows(FirstRow);
            var expenses = entries.Where(e => e.Kind == MoneyEntryDto.Expense).OrderBy(e => e.Date).ToList();
            foreach (var expense in expenses)
            {
                Date(ws, row, 1, expense.Date);
                Text(ws, row, 2, expense.Type);
                Text(ws, row, 3, expense.Note);
                Money(ws, row, 4, expense.Amount);
                row++;
            }
            Total(ws, row, 4, (4, expenses.Sum(e => e.Amount)));
        }

        /// <summary>What was spent on each type, biggest first.</summary>
        private static void SpentOn(IXLWorksheet ws, int row, int columns, List<MoneyEntryDto> entries)
        {
            row = Heading(ws, row, columns, "Spent on");
            foreach (var type in entries.Where(e => e.Kind == MoneyEntryDto.Expense).GroupBy(e => e.Type).OrderByDescending(g => g.Sum(e => e.Amount)))
                row = NameAndAmount(ws, row, type.Key ?? "Other", type.Sum(e => e.Amount));
        }

        /// <summary>Lift charges, parking and so on, below the flats. Nothing when there is none.</summary>
        private static void OtherIncome(IXLWorksheet ws, int row, int columns, List<MoneyEntryDto> entries)
        {
            var income = entries.Where(e => e.Kind == MoneyEntryDto.Income).OrderBy(e => e.Date).ToList();
            if (income.Count == 0) return;
            row = Heading(ws, row, columns, "Other income");
            foreach (var entry in income)
            {
                Text(ws, row, 1, entry.FlatNo ?? "-");
                Text(ws, row, 2, entry.Type);
                Date(ws, row, 3, entry.Date);
                Money(ws, row, 4, entry.Amount);
                Text(ws, row, 5, entry.Note, columns: columns - 4);
                ws.Cell(row, 5).Style.Alignment.Indent = 1;
                row++;
            }
            Total(ws, row, columns, (4, income.Sum(e => e.Amount)));
        }

        // ── Money ────────────────────────────────────────────────────────────

        private static decimal Sum(List<MoneyEntryDto> entries, string kind) => entries.Where(e => e.Kind == kind).Sum(e => e.Amount);

        private static decimal MoneyBefore(AccountsDto accounts, DateOnly day) => accounts.OpeningFund
            + accounts.Entries.Where(e => DateOnly.FromDateTime(e.Date) < day).Sum(e => e.Kind == MoneyEntryDto.Expense ? -e.Amount : e.Amount);

        private static bool IsIn(MoneyEntryDto entry, DateOnly month) => entry.Date.Year == month.Year && entry.Date.Month == month.Month;

        private static string MonthYear(DateOnly month) => month.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
        private static string Day(DateOnly day) => day.ToString("d MMMM", CultureInfo.InvariantCulture);

        // ── Cells ────────────────────────────────────────────────────────────

        private static IXLWorksheet NewSheet(XLWorkbook workbook, string name, string society, string title, double[] widths, bool landscape = false)
        {
            var ws = workbook.AddWorksheet(name);
            ws.Style.Font.FontName = "Arial";
            ws.Style.Font.FontSize = 11;
            ws.ShowGridLines = false;
            ws.RowHeight = 18;
            ws.PageSetup.PaperSize = XLPaperSize.A4Paper;
            ws.PageSetup.PageOrientation = landscape ? XLPageOrientation.Landscape : XLPageOrientation.Portrait;
            ws.PageSetup.FitToPages(1, 0); // one page wide, as long as needed
            ws.PageSetup.Footer.Center.AddText("Made with FlatLedger");
            for (var i = 0; i < widths.Length; i++)
                ws.Column(i + 1).Width = widths[i];

            ws.Cell(1, 1).Value = society;
            ws.Cell(2, 1).Value = title;
            var top = ws.Range(1, 1, 2, widths.Length);
            top.Style.Fill.BackgroundColor = DeepGreen;
            top.Style.Font.FontColor = XLColor.White;
            top.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            ws.Cell(1, 1).Style.Font.FontSize = 16;
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Row(1).Height = 30;
            ws.Row(2).Height = 20;
            return ws;
        }

        private static int Heading(IXLWorksheet ws, int row, int columns, string title)
        {
            ws.Cell(row, 1).Value = title;
            Style(ws.Range(row, 1, row, columns), Mint, bold: true, DeepGreen);
            ws.Row(row).Height = 24;
            return row + 1;
        }

        private static int TableHeader(IXLWorksheet ws, int row, string[] titles, int textColumns = 2)
        {
            for (var i = 0; i < titles.Length; i++)
                Text(ws, row, i + 1, titles[i], i < textColumns ? XLAlignmentHorizontalValues.Left : XLAlignmentHorizontalValues.Right);
            var header = ws.Range(row, 1, row, titles.Length);
            Style(header, Mint, bold: true, DeepGreen);
            header.Style.Alignment.WrapText = true;
            ws.Row(row).Height = 32;
            return row + 1;
        }

        private static int Total(IXLWorksheet ws, int row, int columns, params (int Column, decimal Amount)[] totals)
        {
            for (var i = 1; i <= columns; i++)
                Text(ws, row, i, i == 1 ? "Total" : "");
            foreach (var (column, amount) in totals)
                Money(ws, row, column, amount);
            Style(ws.Range(row, 1, row, columns), LightMint, bold: true);
            return row + 1;
        }

        private static void Note(IXLWorksheet ws, int row, int columns, string note)
        {
            ws.Range(row, 1, row, columns).Merge();
            var cell = ws.Cell(row, 1);
            cell.Value = note;
            cell.Style.Font.FontSize = 10;
            cell.Style.Font.FontColor = Grey;
            cell.Style.Alignment.WrapText = true;
            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            ws.Row(row).Height = 32;
        }

        private static int NameAndAmount(IXLWorksheet ws, int row, string name, decimal amount)
        {
            Text(ws, row, 1, name);
            Money(ws, row, 2, amount);
            return row + 1;
        }

        private static void FlatAndName(IXLWorksheet ws, int row, string flatNo, string? name)
        {
            Text(ws, row, 1, flatNo);
            ws.Cell(row, 1).Style.Font.Bold = true;
            Text(ws, row, 2, name);
        }

        private static void Text(IXLWorksheet ws, int row, int column, string? text, XLAlignmentHorizontalValues align = XLAlignmentHorizontalValues.Left, int columns = 1)
        {
            var cell = Cell(ws, row, column, align, columns);
            cell.Value = text ?? "";
            cell.Style.Alignment.WrapText = true;
        }

        private static void Date(IXLWorksheet ws, int row, int column, DateTime date)
        {
            var cell = Cell(ws, row, column, XLAlignmentHorizontalValues.Left);
            cell.Value = date;
            cell.Style.DateFormat.Format = "d mmm yyyy";
        }

        private static void Money(IXLWorksheet ws, int row, int column, decimal amount, bool bold = false)
        {
            var cell = Cell(ws, row, column, XLAlignmentHorizontalValues.Right);
            cell.Value = amount;
            cell.Style.Font.Bold = bold;
            // Lakhs and crores as written in India: ₹1,24,500. Paise only when there are any.
            var paise = decimal.Truncate(amount) == amount ? "" : ".00";
            cell.Style.NumberFormat.Format =
                $"[>=10000000]\"₹\"##\\,##\\,##\\,##0{paise};[>=100000]\"₹\"##\\,##\\,##0{paise};\"₹\"#,##0{paise}";
        }

        private static IXLCell Cell(IXLWorksheet ws, int row, int column, XLAlignmentHorizontalValues align, int columns = 1)
        {
            var range = ws.Range(row, column, row, column + columns - 1);
            if (columns > 1) range.Merge();
            range.Style.Alignment.Horizontal = align;
            range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            range.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
            range.Style.Border.BottomBorderColor = Line;
            return ws.Cell(row, column);
        }

        private static void Style(IXLRange range, XLColor background, bool bold, XLColor? colour = null)
        {
            range.Style.Fill.BackgroundColor = background;
            range.Style.Font.Bold = bold;
            range.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            if (colour != null) range.Style.Font.FontColor = colour;
        }

        private static byte[] Save(XLWorkbook workbook)
        {
            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            return stream.ToArray();
        }

        /// <summary>2 comes before 10, and 101 before 1001.</summary>
        private sealed class FlatOrder : IComparer<string>
        {
            public static readonly FlatOrder Instance = new();

            public int Compare(string? a, string? b) => string.CompareOrdinal(Key(a), Key(b));

            private static string Key(string? flatNo) =>
                System.Text.RegularExpressions.Regex.Replace(flatNo ?? "", "[0-9]+", m => m.Value.PadLeft(8, '0'));
        }
    }
}
