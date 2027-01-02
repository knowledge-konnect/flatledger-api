using Dapper;
using Microsoft.Extensions.Logging;
using Npgsql;
using SocietyLedger.Application.DTOs.Reports;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Infrastructure.Data;
using SocietyLedger.Infrastructure.Services.Common;
using SocietyLedger.Shared;
using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SocietyLedger.Infrastructure.Persistence.Repositories
{
    public class ReportRepository : IReportRepository
    {
        private readonly IDbConnectionFactory _connectionFactory;
        private readonly ILogger<ReportRepository> _logger;

        public ReportRepository(IDbConnectionFactory connectionFactory, ILogger<ReportRepository> logger)
        {
            _connectionFactory = connectionFactory;
            _logger = logger;
        }

        public async Task<CollectionSummaryDto> GetCollectionSummaryAsync(
            long societyId, string? startPeriod, string? endPeriod, CancellationToken ct = default)
        {
            const string sql = "SELECT public.get_collection_summary(@SocietyId, @StartPeriod, @EndPeriod)";
            var json = await QueryJsonAsync(sql, new { SocietyId = societyId, StartPeriod = startPeriod, EndPeriod = endPeriod }, ct);
            return Deserialize<CollectionSummaryDto>(json) ?? new CollectionSummaryDto();
        }

        public async Task<List<DefaulterDto>> GetDefaultersReportAsync(
            long societyId, decimal minOutstanding = 0, CancellationToken ct = default)
        {
            await using var connection = (NpgsqlConnection)_connectionFactory.CreateConnection();
            await connection.OpenAsync(ct);
            var dues = await connection.QueryAsync<DefaulterDto>(
                SqlQueries.MemberDues, new { SocietyId = societyId }, commandTimeout: 30);
            return dues.Where(d => d.TotalOutstanding > minOutstanding).ToList();
        }

        public async Task<IncomeVsExpenseDto> GetIncomeVsExpenseAsync(
            long societyId, DateOnly? startDate, DateOnly? endDate, CancellationToken ct = default)
        {
            const string sql = "SELECT public.get_income_vs_expense(@SocietyId, @StartDate::date, @EndDate::date)";
            var json = await QueryJsonAsync(sql, DateParams(societyId, startDate, endDate), ct);
            return Deserialize<IncomeVsExpenseDto>(json) ?? new IncomeVsExpenseDto();
        }

        public async Task<FundLedgerReportDto> GetFundLedgerAsync(
            long societyId, DateOnly? startDate, DateOnly? endDate, CancellationToken ct = default)
        {
            const string sql = "SELECT public.get_fund_ledger_report(@SocietyId, @StartDate::date, @EndDate::date)";
            var json = await QueryJsonAsync(sql, DateParams(societyId, startDate, endDate), ct);
            var report = Deserialize<FundLedgerReportDto>(json) ?? new FundLedgerReportDto();

            // The function does not send the category of an expense. Two expenses that match have the same date, amount and note.
            await using var connection = (NpgsqlConnection)_connectionFactory.CreateConnection();
            await connection.OpenAsync(ct);
            var names = (await connection.QueryAsync<ExpenseName>(SqlQueries.ExpenseNames, DateParams(societyId, startDate, endDate), commandTimeout: 30))
                .GroupBy(e => (DateOnly.FromDateTime(e.Date), e.Amount, e.Notes ?? string.Empty))
                .ToDictionary(g => g.Key, g => new Queue<string>(g.Select(e => e.Name)));
            foreach (var entry in report.Entries.Where(e => e.EntryType == "debit"))
                if (names.TryGetValue((entry.Date, entry.Debit, entry.Notes ?? string.Empty), out var left) && left.TryDequeue(out var name))
                    entry.Category = name;

            return report;
        }

        private sealed class ExpenseName
        {
            public DateTime Date { get; set; }
            public decimal Amount { get; set; }
            public string? Notes { get; set; }
            public string Name { get; set; } = null!;
        }

        public async Task<List<DeletedEntryDto>> GetDeletedEntriesAsync(long societyId, CancellationToken ct = default)
        {
            await using var connection = (NpgsqlConnection)_connectionFactory.CreateConnection();
            await connection.OpenAsync(ct);
            return (await connection.QueryAsync<DeletedEntryDto>(
                SqlQueries.DeletedEntries, new { SocietyId = societyId }, commandTimeout: 30)).ToList();
        }

        /// <summary>
        /// Fetches a paginated payment register by calling two PostgreSQL functions in parallel
        /// on separate connections: one for the data page, one for the total row count.
        /// No JSON parsing — Dapper maps directly to <see cref="PaymentRegisterRow"/> then
        /// projects to the public <see cref="PaymentRegisterDto"/>.
        /// </summary>
        public async Task<PagedResult<PaymentRegisterDto>> GetPaymentRegisterAsync(
            long societyId, DateOnly? startDate, DateOnly? endDate,
            int page, int pageSize, CancellationToken ct = default)
        {
            if (page     < 1) page     = 1;
            if (pageSize < 1) pageSize = 50;

            var offset = (page - 1) * pageSize;

            // Two independent read-only queries — run on separate connections so they
            // execute genuinely in parallel without blocking each other.
            await using var dataConn  = (NpgsqlConnection)_connectionFactory.CreateConnection();

            // Open both connections concurrently to minimise connection-acquisition latency.
            await dataConn.OpenAsync(ct);

            const string dataSql =
                "SELECT * FROM public.get_maintenance_payment_register(" +
                "@SocietyId, @StartDate::date, @EndDate::date, @p_limit, @p_offset)";

            // Build parameter bags — date params with explicit DbType.Date so Npgsql
            // sends PostgreSQL 'date' (not 'timestamp without time zone').
            var dataParams  = PagedDateParams(societyId, startDate, endDate, pageSize, offset);

            // Only one query needed; total_count comes from the result set.
            var rows = await dataConn.QueryAsync<PaymentRegisterRow>(
                dataSql, dataParams, commandTimeout: 30);

            // Get total_count from the first row (if any), else 0.
            var totalCount = rows.FirstOrDefault()?.total_count ?? 0L;

            var items = rows
                .Select(r => new PaymentRegisterDto
                {
                    DatePaid    = DateOnly.FromDateTime(r.date_paid),
                    FlatNo      = r.flat_no,
                    OwnerName   = r.owner_name,
                    Amount      = r.amount,
                    Category    = r.category,
                    PaymentMode = r.payment_mode,
                    Reference   = r.reference,
                    Notes       = r.notes,
                    Period      = r.period,
                    PeriodLabel = r.period_label,
                    RecordedBy  = r.recorded_by
                })
                .ToList();   // materialise once; avoid double-enumeration

            return new PagedResult<PaymentRegisterDto>(items, totalCount, page, pageSize);
        }

        public async Task<ExpenseByCategoryDto> GetExpenseByCategoryAsync(
            long societyId, DateOnly? startDate, DateOnly? endDate, CancellationToken ct = default)
        {
            const string sql = "SELECT public.get_expense_by_category(@SocietyId, @StartDate::date, @EndDate::date)";
            var json = await QueryJsonAsync(sql, DateParams(societyId, startDate, endDate), ct);
            return Deserialize<ExpenseByCategoryDto>(json) ?? new ExpenseByCategoryDto();
        }

        public async Task<MonthlyReportDto> GetMonthlyReportDataAsync(
            long societyId, int year, int month, CancellationToken ct = default)
        {
            const string sql = "SELECT public.get_monthly_report(@SocietyId, @Year, @Month)";
            var p = new DynamicParameters();
            p.Add("SocietyId", societyId);
            p.Add("Year", year);
            p.Add("Month", month);
            var json = await QueryJsonAsync(sql, p, ct);
            var report = Deserialize<MonthlyReportDto>(json) ?? new MonthlyReportDto();
            CountEveryFlatThatOwes(report);
            return report;
        }

        public async Task<AccountsDto?> GetAccountsAsync(long societyId, CancellationToken ct = default)
        {
            await using var connection = (NpgsqlConnection)_connectionFactory.CreateConnection();
            await connection.OpenAsync(ct);
            var society = new { SocietyId = societyId };
            var accounts = await connection.QueryFirstOrDefaultAsync<AccountsDto>(SqlQueries.SocietyAndOpeningFund, society, commandTimeout: 30);
            if (accounts == null)
                return null;
            accounts.Entries = (await connection.QueryAsync<MoneyEntryDto>(SqlQueries.MoneyEntries, society, commandTimeout: 30)).ToList();
            accounts.Bills = (await connection.QueryAsync<FlatBillDto>(SqlQueries.BillsWithPaid, society, commandTimeout: 30)).ToList();
            return accounts;
        }

        /// <summary>
        /// The database function counts a flat as paid when this month is paid, even if it still owes
        /// older dues. Here every flat with a balance is pending, so the report matches the dues list.
        /// </summary>
        private static void CountEveryFlatThatOwes(MonthlyReportDto report)
        {
            if (report.PaymentSummary == null || report.FlatDetails == null)
                return;

            var owing = report.FlatDetails.Where(f => f.BalanceAmount > 0).ToList();
            report.PaymentSummary.Pending = owing.Count;
            report.PaymentSummary.Paid = report.FlatDetails.Count - owing.Count;
            report.PaymentSummary.PendingAmount = owing.Sum(f => f.BalanceAmount);
            report.Alerts = [owing.Count > 0 ? $"{owing.Count} flat(s) have pending payments" : "All flats have cleared dues"];
            report.Summary = $"Total maintenance collection ₹{report.FundPosition.Collected}, other income ₹{report.PaymentSummary.OtherIncome}, "
                + $"expenses ₹{report.FundPosition.Expenses}. {owing.Count} flat(s) have pending dues.";
        }

        // ------------------------------------------------------------------ //
        //  Helpers                                                             //
        // ------------------------------------------------------------------ //

        private async Task<string> QueryJsonAsync(string sql, object parameters, CancellationToken ct)
        {
            using var connection = _connectionFactory.CreateConnection() as NpgsqlConnection;
            await connection!.OpenAsync(ct);
            var result = await connection.QueryFirstOrDefaultAsync<string>(sql, parameters, commandTimeout: 30);
            return result ?? "{}";
        }

        private static T? Deserialize<T>(string json)
        {
            if (string.IsNullOrWhiteSpace(json) || json == "{}")
                return default;

            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                NumberHandling = JsonNumberHandling.AllowReadingFromString
            };

            try
            {
                using var doc = JsonDocument.Parse(json);
                var payload = UnwrapFunctionResult(doc.RootElement);

                if (payload.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    return default;

                if (payload.ValueKind == JsonValueKind.String)
                {
                    var inner = payload.GetString();
                    if (string.IsNullOrWhiteSpace(inner))
                        return default;

                    return Deserialize<T>(inner);
                }

                return JsonSerializer.Deserialize<T>(payload.GetRawText(), options);
            }
            catch
            {
                try
                {
                    return JsonSerializer.Deserialize<T>(json, options);
                }
                catch
                {
                    return default;
                }
            }
        }

        private static JsonElement UnwrapFunctionResult(JsonElement root)
        {
            // Unwrap single-item arrays returned by some SQL function call shapes.
            while (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 1)
            {
                root = root[0];
            }

            // Unwrap single-property objects where the value is the actual payload.
            while (root.ValueKind == JsonValueKind.Object)
            {
                var props = root.EnumerateObject().ToList();
                if (props.Count != 1)
                    break;

                root = props[0].Value;
            }

            return root;
        }

        /// <summary>
        /// Date-only parameters (no pagination). Used by all non-paginated report queries.
        /// </summary>
        private static DynamicParameters DateParams(long societyId, DateOnly? start, DateOnly? end)
        {
            var p = new DynamicParameters();
            p.Add("SocietyId", societyId);
            // Npgsql 6+ maps DateOnly → PostgreSQL 'date', avoiding ambiguous timestamp inference.
            p.Add("StartDate", start.HasValue ? (object)start.Value : DBNull.Value, DbType.Date);
            p.Add("EndDate",   end.HasValue   ? (object)end.Value   : DBNull.Value, DbType.Date);
            return p;
        }

        /// <summary>
        /// Date + pagination parameters for <c>get_maintenance_payment_register</c>.
        /// </summary>
        private static DynamicParameters PagedDateParams(
            long societyId, DateOnly? start, DateOnly? end, int limit, int offset)
        {
            var p = DateParams(societyId, start, end);
            p.Add("p_limit",  limit);
            p.Add("p_offset", offset);
            return p;
        }

        // ------------------------------------------------------------------ //
        //  Private Dapper projection type                                     //
        //                                                                     //
        //  Property names intentionally use snake_case to match the column    //
        //  names returned by get_maintenance_payment_register exactly.        //
        //  Dapper matches constructor parameter names to column names in a    //
        //  case-insensitive comparison — no custom type mapper required.      //
        //  This record stays private; callers always receive PaymentRegisterDto.
        // ------------------------------------------------------------------ //
        //  Settable properties, not a constructor: a constructor breaks as    //
        //  soon as the function returns one more column.                      //
        private sealed class PaymentRegisterRow
        {
            public DateTime date_paid { get; init; }
            public string flat_no { get; init; } = string.Empty;
            public string owner_name { get; init; } = string.Empty;
            public decimal amount { get; init; }
            public string? category { get; init; }
            public string? payment_mode { get; init; }
            public string? reference { get; init; }
            public string? notes { get; init; }
            public string? period { get; init; }
            public string? period_label { get; init; }
            public string? recorded_by { get; init; }
            public long total_count { get; init; }
        }
    }
}
