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
            var income = entries.Where(e => e.Kind == MoneyEntryDto.Income).OrderBy(e => e.Date).ToList();
            var expenses = entries.Where(e => e.Kind == MoneyEntryDto.Expense).OrderBy(e => e.Date).ToList();
            var paidFlats = entries.Where(e => e.Kind == MoneyEntryDto.Maintenance).Select(e => e.FlatNo).Distinct().Count();
            decimal maintenance = Sum(entries, MoneyEntryDto.Maintenance), otherIncome = income.Sum(e => e.Amount), spent = expenses.Sum(e => e.Amount);
            var start = MoneyBefore(accounts, month);
            var accountsFrom = DateOnly.FromDateTime(accounts.StartDate);
            var nextMonth = month.AddMonths(1);

            using var workbook = new XLWorkbook();

            var ws = NewSheet(workbook, "Accounts", accounts.SocietyName, $"Accounts for {title}", [18, 22, 32, 16]);
            var row = MoneyOn(ws, FirstRow, $"Money on {Day(month < accountsFrom ? accountsFrom : month)}", start) + 1;

            row = Heading(ws, row, "Money received", "From", "Details", "Amount");
            row = Entry(ws, row, null, "Maintenance", $"{paidFlats} {(paidFlats == 1 ? "flat" : "flats")}", maintenance);
            foreach (var entry in income)
                row = Entry(ws, row, entry.Date, entry.Type, string.Join(", ", new[] { entry.FlatNo is null ? null : $"Flat {entry.FlatNo}", entry.Note }.Where(x => !string.IsNullOrWhiteSpace(x))), entry.Amount);
            row = Total(ws, row, "Total received", 4, (4, maintenance + otherIncome)) + 1;

            row = Heading(ws, row, "Money spent", "Spent on", "Details", "Amount");
            foreach (var expense in expenses)
                row = Entry(ws, row, expense.Date, expense.Type, expense.Note, expense.Amount);
            row = Total(ws, row, "Total spent", 4, (4, spent)) + 1;

            MoneyOn(ws, row, nextMonth <= BillingPeriodPolicy.Today() ? $"Money left on {Day(nextMonth.AddDays(-1))}" : "Money left today", start + maintenance + otherIncome - spent);
            ws.Range(row, 1, row, 4).Style.Fill.BackgroundColor = Gold;

            // Who paid
            var period = Period(month);
            var paidOn = accounts.Bills.Where(b => b.Period == period).ToLookup(b => b.FlatNo, b => b.PaidOn);
            var hasOld = flats.Any(f => f.OpeningBalance != 0);
            string[] titles = ["Flat", "Name", .. hasOld ? ["Old balance"] : Array.Empty<string>(), $"{MonthName(month)} bill", "Paid", "Paid on", "Still to pay", "Status"];
            ws = NewSheet(workbook, "Flats", accounts.SocietyName, $"Who paid for {title}", [10, 22, .. hasOld ? [13d] : Array.Empty<double>(), 13, 13, 14, 13, 18], landscape: true);
            TopLine(ws, titles.Length, $"{flats.Count(f => f.BalanceAmount <= 0)} of {flats.Count} flats paid. {Rupees(flats.Sum(ToPay))} still to pay.");
            row = TableHeader(ws, titles, textColumns: 2);
            var bill = hasOld ? 4 : 3; // the columns after the old balance
            foreach (var flat in flats.OrderBy(f => f.FlatNo, FlatOrder.Instance))
            {
                // Paid ahead, and not used for a bill yet
                var extra = Math.Max(0, -flat.BalanceAmount) + accounts.Entries.Where(e => e.FlatNo == flat.FlatNo && DateOnly.FromDateTime(e.Date) < nextMonth).Sum(e => e.PaidAhead);
                FlatAndName(ws, row, flat.FlatNo, flat.OwnerName ?? flat.TenantName);
                if (hasOld) Money(ws, row, 3, flat.OpeningBalance, dash: true);
                Money(ws, row, bill, flat.CurrentBill, dash: true);
                Money(ws, row, bill + 1, flat.CurrentPaid, dash: true);
                Date(ws, row, bill + 2, paidOn[flat.FlatNo].Max());
                Money(ws, row, bill + 3, ToPay(flat), dash: true);
                ws.Cell(row, bill + 3).Style.Font.Bold = true;
                var (word, colour) = flat.BalanceAmount > 0 ? flat.CurrentPaid > 0 ? ("Part paid", LightGold) : ("Not paid", null)
                    : extra > 0 ? ($"Paid {Rupees(extra)} extra", Gold) : ("Paid", Gold);
                Text(ws, row, bill + 4, word, XLAlignmentHorizontalValues.Center);
                if (colour != null) ws.Cell(row, bill + 4).Style.Fill.BackgroundColor = colour;
                else ws.Cell(row, bill + 4).Style.Font.FontColor = Red;
                row++;
            }
            row = Total(ws, row, "Total", titles.Length,
                [.. hasOld ? [(3, flats.Sum(f => f.OpeningBalance))] : Array.Empty<(int, decimal)>(), (bill, flats.Sum(f => f.CurrentBill)), (bill + 1, flats.Sum(f => f.CurrentPaid)), (bill + 3, flats.Sum(ToPay))]);
            Note(ws, row, titles.Length, $"Old balance is what was not paid from earlier months. If a flat pays for {MonthName(month)} in {MonthName(nextMonth)}, that money is in the {MonthName(nextMonth)} accounts.");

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

            var ws = NewSheet(workbook, "Accounts", accounts.SocietyName, $"Accounts for {title}", [22, 15, 15, 15, 15, 15], landscape: true);
            var row = TableHeader(ws, ["Month", "Money at start", "Maintenance", "Other income", "Spent", "Money left"], textColumns: 1);
            var start = months.Count > 0 ? MoneyBefore(accounts, months[0]) : accounts.OpeningFund;
            var left = start;
            foreach (var month in months)
            {
                var own = entries.Where(e => IsIn(e, month)).ToList();
                decimal maintenance = Sum(own, MoneyEntryDto.Maintenance), income = Sum(own, MoneyEntryDto.Income), spent = Sum(own, MoneyEntryDto.Expense);
                Text(ws, row, 1, MonthYear(month));
                Money(ws, row, 2, left, dash: true);
                Money(ws, row, 3, maintenance, dash: true);
                Money(ws, row, 4, income, dash: true);
                Money(ws, row, 5, spent, dash: true);
                left += maintenance + income - spent;
                Money(ws, row, 6, left);
                ws.Cell(row, 6).Style.Font.Bold = true;
                row++;
            }
            row = Total(ws, row, "Full year", 6, (2, start), (3, Sum(entries, MoneyEntryDto.Maintenance)), (4, Sum(entries, MoneyEntryDto.Income)), (5, Sum(entries, MoneyEntryDto.Expense)), (6, left));
            ws.Cell(row - 1, 6).Style.Fill.BackgroundColor = Gold;

            row = Heading(ws, row + 1, "Spent in the year", "Amount");
            foreach (var type in entries.Where(e => e.Kind == MoneyEntryDto.Expense).GroupBy(e => e.Type).OrderByDescending(g => g.Sum(e => e.Amount)))
            {
                Text(ws, row, 1, type.Key);
                Money(ws, row, 2, type.Sum(e => e.Amount));
                row++;
            }
            row = Total(ws, row, "Total spent", 2, (2, Sum(entries, MoneyEntryDto.Expense)));
            Note(ws, row, 6, "Each expense with its date is in the Excel file of that month.");

            // Who paid
            var periods = months.Select(Period).ToList();
            var bills = accounts.Bills.Where(b => periods.Contains(b.Period)).ToList();
            var older = accounts.Bills.Where(b => string.CompareOrdinal(b.Period, Period(firstMonth)) < 0 && b.Amount != b.Paid).ToList();
            var hasOld = older.Count > 0;
            string[] titles = ["Flat", "Name", .. months.Select(m => m.ToString("MMM yy", CultureInfo.InvariantCulture)), "Total paid", .. hasOld ? ["Old balance"] : Array.Empty<string>(), "Still to pay"];
            var width = titles.Length;
            var paid = periods.Count + 3;
            ws = NewSheet(workbook, "Flats", accounts.SocietyName, $"Maintenance paid, {title}", [10, 22, .. Enumerable.Repeat(13d, width - 2)], landscape: true);
            row = TableHeader(ws, titles, textColumns: 2);
            foreach (var flat in bills.Concat(older).GroupBy(b => (b.FlatNo, b.Name)).OrderBy(g => g.Key.FlatNo, FlatOrder.Instance))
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
                    Money(ws, row, 3 + i, bill.Paid, dash: true);
                    if (bill.Paid >= bill.Amount) ws.Cell(row, 3 + i).Style.Fill.BackgroundColor = LightGold;
                }
                Money(ws, row, paid, flat.Where(bills.Contains).Sum(b => b.Paid), dash: true);
                if (hasOld) Money(ws, row, paid + 1, flat.Where(older.Contains).Sum(b => b.Amount - b.Paid), dash: true);
                Money(ws, row, width, flat.Sum(b => b.Amount - b.Paid), dash: true);
                ws.Cell(row, width).Style.Font.Bold = true;
                row++;
            }
            row = Total(ws, row, "Total", width,
                [.. periods.Select((p, i) => (3 + i, bills.Where(b => b.Period == p).Sum(b => b.Paid))), (paid, bills.Sum(b => b.Paid)), .. hasOld ? [(paid + 1, older.Sum(b => b.Amount - b.Paid))] : Array.Empty<(int, decimal)>(), (width, bills.Concat(older).Sum(b => b.Amount - b.Paid))]);
            Note(ws, row, width, "Yellow means the bill of that month is fully paid. Each amount is for the bill of that month, paid on any date.");

            return Save(workbook);
        }

        // ── Lines of the Accounts sheet ──────────────────────────────────────

        private static int MoneyOn(IXLWorksheet ws, int row, string title, decimal amount)
        {
            for (var i = 1; i <= 4; i++)
                Text(ws, row, i, "");
            ws.Range(row, 1, row, 3).Merge();
            ws.Cell(row, 1).Value = title;
            Money(ws, row, 4, amount);
            ws.Range(row, 1, row, 4).Style.Font.Bold = true;
            ws.Row(row).Height = 26;
            return row + 1;
        }

        private static int Entry(IXLWorksheet ws, int row, DateTime? date, string? type, string? details, decimal amount)
        {
            Date(ws, row, 1, date);
            Text(ws, row, 2, type);
            Text(ws, row, 3, details);
            Money(ws, row, 4, amount);
            return row + 1;
        }

        // ── Money ────────────────────────────────────────────────────────────

        private static decimal Sum(List<MoneyEntryDto> entries, string kind) => entries.Where(e => e.Kind == kind).Sum(e => e.Amount);

        private static decimal MoneyBefore(AccountsDto accounts, DateOnly day) => accounts.OpeningFund
            + accounts.Entries.Where(e => DateOnly.FromDateTime(e.Date) < day).Sum(e => e.Kind == MoneyEntryDto.Expense ? -e.Amount : e.Amount);

        private static bool IsIn(MoneyEntryDto entry, DateOnly month) => entry.Date.Year == month.Year && entry.Date.Month == month.Month;

        private static decimal ToPay(FlatDetailDto flat) => Math.Max(0, flat.BalanceAmount);

        private static string Rupees(decimal amount) => "₹" + amount.ToString("#,##0.##", CultureInfo.GetCultureInfo("en-IN"));

        private static string Period(DateOnly month) => month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        private static string MonthName(DateOnly month) => month.ToString("MMMM", CultureInfo.InvariantCulture);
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

        /// <summary>A heading with the names of the columns next to it. Only the last one is over amounts.</summary>
        private static int Heading(IXLWorksheet ws, int row, params string[] titles)
        {
            for (var i = 0; i < titles.Length; i++)
                Text(ws, row, i + 1, titles[i], i < titles.Length - 1 ? XLAlignmentHorizontalValues.Left : XLAlignmentHorizontalValues.Right);
            Style(ws.Range(row, 1, row, titles.Length), Mint, bold: true, DeepGreen);
            ws.Row(row).Height = 32;
            return row + 1;
        }

        private static void TopLine(IXLWorksheet ws, int columns, string text)
        {
            ws.Range(3, 1, 3, columns).Merge();
            ws.Cell(3, 1).Value = text;
            ws.Cell(3, 1).Style.Font.Bold = true;
            ws.Cell(3, 1).Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            ws.Row(3).Height = 28;
        }

        /// <summary>The column names. They stay in view when scrolling, and come again on each printed page.</summary>
        private static int TableHeader(IXLWorksheet ws, string[] titles, int textColumns)
        {
            for (var i = 0; i < titles.Length; i++)
                Text(ws, FirstRow, i + 1, titles[i], i < textColumns ? XLAlignmentHorizontalValues.Left : titles[i] == "Status" ? XLAlignmentHorizontalValues.Center : XLAlignmentHorizontalValues.Right);
            Style(ws.Range(FirstRow, 1, FirstRow, titles.Length), Mint, bold: true, DeepGreen);
            ws.Row(FirstRow).Height = 32;
            ws.SheetView.Freeze(FirstRow, textColumns);
            ws.PageSetup.SetRowsToRepeatAtTop(1, FirstRow);
            return FirstRow + 1;
        }

        private static int Total(IXLWorksheet ws, int row, string title, int columns, params (int Column, decimal Amount)[] totals)
        {
            for (var i = 1; i <= columns; i++)
                Text(ws, row, i, i == 1 ? title : "");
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

        private static void FlatAndName(IXLWorksheet ws, int row, string flatNo, string? name)
        {
            Text(ws, row, 1, flatNo);
            ws.Cell(row, 1).Style.Font.Bold = true;
            Text(ws, row, 2, name);
        }

        private static void Text(IXLWorksheet ws, int row, int column, string? text, XLAlignmentHorizontalValues align = XLAlignmentHorizontalValues.Left)
        {
            var cell = Cell(ws, row, column, align);
            cell.Value = text ?? "";
            cell.Style.Alignment.WrapText = true;
        }

        private static void Date(IXLWorksheet ws, int row, int column, DateTime? date)
        {
            // Left in a list of entries, right between amounts
            var cell = Cell(ws, row, column, column == 1 ? XLAlignmentHorizontalValues.Left : XLAlignmentHorizontalValues.Right);
            if (date is null) return;
            cell.Value = date.Value;
            cell.Style.DateFormat.Format = "d mmm yyyy";
        }

        /// <param name="dash">Shows - in place of ₹0, so the real amounts are easy to see in a big table.</param>
        private static void Money(IXLWorksheet ws, int row, int column, decimal amount, bool dash = false)
        {
            var cell = Cell(ws, row, column, XLAlignmentHorizontalValues.Right);
            cell.Value = amount;
            // Lakhs and crores as written in India: ₹1,24,500. Paise only when there are any.
            var paise = decimal.Truncate(amount) == amount ? "" : ".00";
            cell.Style.NumberFormat.Format = dash && amount == 0 ? "\"-\""
                : $"[>=10000000]\"₹\"##\\,##\\,##\\,##0{paise};[>=100000]\"₹\"##\\,##\\,##0{paise};\"₹\"#,##0{paise}";
        }

        private static IXLCell Cell(IXLWorksheet ws, int row, int column, XLAlignmentHorizontalValues align)
        {
            var cell = ws.Cell(row, column);
            cell.Style.Alignment.Horizontal = align;
            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            cell.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
            cell.Style.Border.BottomBorderColor = Line;
            return cell;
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
