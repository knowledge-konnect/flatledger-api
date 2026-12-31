using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using SocietyLedger.Application.DTOs.Billing;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Infrastructure.Persistence.Contexts;
using SocietyLedger.Infrastructure.Persistence.Entities;
using SocietyLedger.Infrastructure.Services.Common;
using System.Diagnostics;
using System.Globalization;

namespace SocietyLedger.Infrastructure.Services
{
    public sealed class BillingService : IBillingService
    {
        private readonly AppDbContext _db;
        private readonly IUserContext _userContext;
        private readonly ILogger<BillingService> _logger;

        public BillingService(AppDbContext db, IUserContext userContext, ILogger<BillingService> logger)
        {
            _db          = db;
            _userContext = userContext;
            _logger      = logger;
        }

        // ------------------------------------------------------------------ //
        //  Generate bills manually for a given period                          //
        // ------------------------------------------------------------------ //

        /// <summary>
        /// Generates bills manually for a given period. Throws if bills already exist or period is too far in the future.
        /// </summary>
        public async Task<GenerateBillsResponse> GenerateBillsAsync(long userId, string period)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var onboardingDate = await GetOnboardingDateAsync(societyId);
            ValidateBillingPeriod(period, onboardingDate);
            SocietyAccounts.CheckStarted(await _db.HasStartedAsync(societyId));
            var outcome = await GenerateForSocietyAsync(societyId, period, "manual", userId);
            if (outcome.ActiveFlats == 0)
                throw new NotFoundException("Flats", $"No active flats found for society {societyId}.");
            _logger.LogInformation("Bills generated: societyId={SocietyId}, period={Period}, created={Created}, skipped={Skipped}, by={UserId}", societyId, period, outcome.Created, outcome.Skipped, userId);
            var zeroBillCount = outcome.ZeroAmountBills;
            var warnings = zeroBillCount > 0
                ? new List<string> { $"{zeroBillCount} flat(s) were not billed because no maintenance amount is set. Set the amount and generate again." }
                : null;
            return new GenerateBillsResponse(period, outcome.Created, warnings, outcome.ActiveFlats, outcome.Skipped, outcome.Failed, outcome.BilledAmount, outcome.MissingFlatIds);
        }

        // ------------------------------------------------------------------ //
        //  Billing status check for the current calendar month                //
        // ------------------------------------------------------------------ //

        /// <summary>
        /// Checks billing status for the requested month, defaulting to the current India month.
        /// </summary>
        public async Task<BillingStatusResponse> GetBillingStatusAsync(long userId, string? period = null)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);

            var requestedPeriod = string.IsNullOrWhiteSpace(period) ? GetCurrentIndiaPeriod() : period;
            if (requestedPeriod.Length != 7 || requestedPeriod[4] != '-' ||
                !int.TryParse(requestedPeriod.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) ||
                !int.TryParse(requestedPeriod.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month) ||
                year < 1 || month is < 1 or > 12)
            {
                throw new ArgumentException("Billing period must use YYYY-MM format.", nameof(period));
            }

            var generatedCount = await _db.bills
                .Where(b => b.society_id == societyId
                         && b.period == requestedPeriod
                         && !b.is_deleted
                         && b.status_code != "cancelled")
                .Select(b => b.flat_id)
                .Distinct()
                .CountAsync();
            var hasDefaultCharge = await _db.maintenance_configs
                .AnyAsync(c => c.society_id == societyId && c.default_monthly_charge > 0);
            var activeFlatCount = await _db.flats
                .CountAsync(f => f.society_id == societyId && !f.is_deleted && (hasDefaultCharge || f.maintenance_amount > 0));

            return new BillingStatusResponse(
                CurrentMonth   : requestedPeriod,
                IsGenerated    : activeFlatCount > 0 && generatedCount >= activeFlatCount,
                GeneratedCount : generatedCount
            );
        }

        // ------------------------------------------------------------------ //
        //  Automated monthly bill generation — called by Hangfire job AND     //
        //  the manual admin trigger endpoint.                                  //
        //  All business logic lives here; callers only orchestrate.           //
        // ------------------------------------------------------------------ //

        /// <summary>
        /// Generates monthly bills for all societies with active flats. Called by Hangfire job and manual admin trigger.
        /// </summary>
        public async Task<BillingResult> GenerateMonthlyBillsAsync(DateTime billingMonth)
        {
            var stopwatch = Stopwatch.StartNew();
            var period = billingMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (!BillingPeriodPolicy.IsValid(period))
                throw new ValidationException("Billing period must use YYYY-MM format.");
            if (!BillingPeriodPolicy.IsAllowed(period, DateTimeOffset.UtcNow))
                throw new ValidationException($"Future billing periods are not allowed. Current India billing period is {GetCurrentIndiaPeriod()}.");
            int totalFlatsProcessed = 0;
            int billsCreated        = 0;
            int billsSkipped        = 0;
            int failedSocieties     = 0;
            int existingBills = 0;
            int failedBills = 0;
            decimal totalBilledAmount = 0m;
            var missingFlatIds = new List<long>();

            _logger.LogInformation(
                "GenerateMonthlyBillsAsync started. BillingMonth={BillingMonth:yyyy-MM}",
                billingMonth);

            // ---- 1. Collect all distinct society IDs that have active flats ----------
            var societyIds = await _db.flats
                .Where(f => !f.is_deleted)
                .Select(f => f.society_id)
                .Distinct()
                .ToListAsync();

            if (societyIds.Count == 0)
            {
                stopwatch.Stop();
                _logger.LogWarning(
                    "GenerateMonthlyBillsAsync: no active societies/flats found. Period={Period}",
                    period);

                return new BillingResult
                {
                    TotalFlatsProcessed = 0,
                    BillsCreated        = 0,
                    BillsSkipped        = 0,
                    ExecutionTime       = stopwatch.Elapsed,
                    Success             = true,
                    ErrorMessage        = "No active societies with flats found."
                };
            }

            // ---- 2. Process each society independently ----------------------------
            foreach (var societyId in societyIds)
            {
                try
                {
                    var onboardingDate = await GetOnboardingDateAsync(societyId);
                    // A society cannot receive bills before its financial start
                    // month. Scheduled execution should skip such societies,
                    // rather than report a failed generation run.
                    if (!BillingPeriodPolicy.IsAllowed(period, DateTimeOffset.UtcNow, onboardingDate) || !await _db.HasStartedAsync(societyId))
                    {
                        _logger.LogInformation(
                            "Society {SocietyId}: no bills for {Period}; accounts start on {OnboardingDate} or setup is not finished",
                            societyId, period, onboardingDate);
                        continue;
                    }

                    var outcome = await GenerateForSocietyAsync(societyId, period, "scheduled", null);
                    totalFlatsProcessed += outcome.ActiveFlats;
                    billsCreated += outcome.Created;
                    billsSkipped += outcome.Skipped;
                    existingBills += outcome.Skipped;
                    totalBilledAmount += outcome.BilledAmount;
                    failedBills += outcome.Failed;
                    missingFlatIds.AddRange(outcome.MissingFlatIds);
                }
                catch (Exception ex)
                {
                    foreach (var entry in _db.ChangeTracker.Entries<bill>().Where(e => e.State == EntityState.Added).ToList()) entry.State = EntityState.Detached;
                    // Log the failure for this society but continue processing others.
                    // A failure in one society must NOT prevent billing for the remaining ones.
                    _logger.LogError(
                        ex,
                        "Society {SocietyId}: billing failed for period {Period}. Error: {Error}",
                        societyId, period, ex.Message);

                    failedSocieties++;
                    var societyFlatIds = await _db.flats.AsNoTracking().Where(f => f.society_id == societyId && !f.is_deleted).Select(f => f.id).ToListAsync();
                    var billedFlatIds = await _db.bills.AsNoTracking().Where(b => b.society_id == societyId && b.period == period && !b.is_deleted).Select(b => b.flat_id).ToListAsync();
                    totalFlatsProcessed += societyFlatIds.Count;
                    existingBills += societyFlatIds.Intersect(billedFlatIds).Count();
                    billsSkipped += societyFlatIds.Intersect(billedFlatIds).Count();
                    var missing = societyFlatIds.Except(billedFlatIds).ToArray();
                    failedBills += missing.Length;
                    missingFlatIds.AddRange(missing);
                }
            }

            stopwatch.Stop();

            var hasFailures = failedSocieties > 0;

            if (hasFailures)
                _logger.LogWarning(
                    "GenerateMonthlyBillsAsync completed with partial failures. Period={Period}, " +
                    "TotalFlatsProcessed={TotalFlatsProcessed}, BillsCreated={BillsCreated}, " +
                    "BillsSkipped={BillsSkipped}, FailedSocieties={FailedSocieties}, Duration={Duration:c}",
                    period, totalFlatsProcessed, billsCreated, billsSkipped, failedSocieties, stopwatch.Elapsed);
            else
                _logger.LogInformation(
                    "GenerateMonthlyBillsAsync completed. Period={Period}, " +
                    "TotalFlatsProcessed={TotalFlatsProcessed}, BillsCreated={BillsCreated}, " +
                    "BillsSkipped={BillsSkipped}, Duration={Duration:c}",
                    period, totalFlatsProcessed, billsCreated, billsSkipped, stopwatch.Elapsed);

            return new BillingResult
            {
                TotalFlatsProcessed = totalFlatsProcessed,
                BillsCreated        = billsCreated,
                BillsSkipped        = billsSkipped,
                ExistingBills       = existingBills,
                FailedBills         = failedBills,
                TotalBilledAmount   = totalBilledAmount,
                MissingFlatIds      = missingFlatIds.Distinct().ToArray(),
                FailedSocieties     = failedSocieties,
                ExecutionTime       = stopwatch.Elapsed,
                Success             = !hasFailures,
                ErrorMessage        = hasFailures
                    ? $"{failedSocieties} society(s) failed to process for period {period}. Check logs for details."
                    : null
            };
        }

        /// <summary>
        /// Generates a bill for a single flat for the given month if it does not already exist.
        /// </summary>
        public async Task GenerateBillForFlatAsync(Guid flatPublicId, long userId, DateTime billingMonth)
        {
            var period = billingMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var societyId = await _userContext.GetSocietyIdAsync(userId);

            var flat = await _db.flats
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.public_id == flatPublicId
                                       && f.society_id == societyId
                                       && !f.is_deleted);

            if (flat == null)
                throw new NotFoundException("Flat", $"Flat with public id {flatPublicId} not found or does not belong to this society.");

            var onboardingDate = await GetOnboardingDateAsync(societyId);
            // During setup, and in a month before the first bill, there is nothing to make yet.
            if (!BillingPeriodPolicy.IsAllowed(period, DateTimeOffset.UtcNow, onboardingDate) || !await _db.HasStartedAsync(societyId))
                return;

            // Check if bill already exists for this flat and period
            var exists = await _db.bills.AnyAsync(b => b.flat_id == flat.id && b.period == period && !b.is_deleted);
            if (exists)
                return; // Idempotent: do nothing if bill already exists

            // Get society maintenance config
            var maintConfig = await _db.maintenance_configs
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.society_id == flat.society_id);

            var amount = ResolveMaintenanceAmount(flat.maintenance_amount, maintConfig?.default_monthly_charge ?? 0m);
            if (amount <= 0)
                return; // No amount set yet. A ₹0 bill would stop the real one from being made later.

            var now = DateTime.UtcNow;
            var bill = new bill
            {
                society_id   = flat.society_id,
                flat_id      = flat.id,
                period       = period,
                amount       = amount,
                due_date     = ResolveDueDate(period, maintConfig?.due_day_of_month ?? 1),
                status_code  = BillStatusCodes.Unpaid,
                generated_by = null,
                generated_at = now,
                created_at   = now,
                is_deleted   = false,
                source       = "flat-create"
            };

            try
            {
                await using var tx = await _db.Database.BeginTransactionAsync();
                await _db.bills.AddAsync(bill);
                await _db.SaveChangesAsync();
                await UseAdvancesAsync(societyId, [flat.id]);
                await tx.CommitAsync();
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                _db.Entry(bill).State = EntityState.Detached;
                return;
            }

            _logger.LogInformation("Generated bill for flat {FlatId}, period {Period}", flat.id, period);
        }

        /// <summary>
        /// Corrects the amount of one bill. A cancelled bill stays with amount 0, so it is not made again,
        /// and it can be brought back by entering the right amount.
        /// </summary>
        public async Task CorrectBillAsync(Guid billPublicId, long userId, CorrectBillRequest request)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var flatId = await _db.bills
                .Where(b => b.public_id == billPublicId && b.society_id == societyId && !b.is_deleted)
                .Select(b => (long?)b.flat_id)
                .FirstOrDefaultAsync()
                ?? throw new NotFoundException("Bill", billPublicId.ToString());

            await using var tx = await _db.Database.BeginTransactionAsync();

            // Same lock the payment screens take, so a payment can't come in midway.
            await _db.Database.ExecuteSqlRawAsync(SqlQueries.LockFlatById,
                new NpgsqlParameter("FlatId", flatId), new NpgsqlParameter("SocietyId", societyId));

            var bill = await _db.bills.FirstAsync(b => b.public_id == billPublicId);
            var paid = bill.paid_amount ?? 0m;
            if (request.Amount < paid)
                throw new ConflictException($"\u20b9{paid:N2} is already paid for this bill. Undo that payment first.");

            _db.audit_logs.Add(new audit_log
            {
                society_id = societyId,
                table_name = "bills",
                record_id = bill.id,
                record_public_id = bill.public_id,
                action = "UPDATE",
                changed_by = userId,
                changed_at = DateTime.UtcNow,
                diff = JsonSerializer.Serialize(new { before = bill.amount, after = request.Amount }),
                metadata = JsonSerializer.Serialize(new { bill.period, reason = request.Reason.Trim() })
            });
            bill.amount = request.Amount;
            bill.updated_at = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            await _db.Database.ExecuteSqlRawAsync(SqlQueries.RecalculateBillPayment,
                new NpgsqlParameter("BillId", bill.id), new NpgsqlParameter("Now", DateTime.UtcNow));
            await UseAdvancesAsync(societyId, [flatId]);
            await tx.CommitAsync();

            _logger.LogInformation("Bill {BillPublicId} corrected by user {UserId}", billPublicId, userId);
        }

        private async Task<GenerationOutcome> GenerateForSocietyAsync(long societyId, string period, string source, long? userId)
        {
            var flats = await _db.flats.AsNoTracking()
                .Where(f => f.society_id == societyId && !f.is_deleted)
                .Select(f => new { f.id, f.maintenance_amount })
                .ToListAsync();
            var existingIds = await _db.bills.Where(b => b.society_id == societyId && b.period == period && !b.is_deleted).Select(b => b.flat_id).ToHashSetAsync();
            var activeIds = flats.Select(f => f.id).ToHashSet();
            var existing = existingIds.Where(activeIds.Contains).ToHashSet();
            var maintConfig = await _db.maintenance_configs.AsNoTracking()
                .Where(c => c.society_id == societyId)
                .Select(c => new { c.default_monthly_charge, c.due_day_of_month })
                .FirstOrDefaultAsync();
            var defaultCharge = maintConfig?.default_monthly_charge ?? 0m;
            var candidates = flats.Where(f => !existing.Contains(f.id)).ToList();
            if (candidates.Count == 0) return new GenerationOutcome(flats.Count, 0, existing.Count, 0, 0, 0, Array.Empty<long>());

            // Flats without an amount are left out, so they can be billed once an amount is set.
            var withoutAmount = candidates.RemoveAll(f => ResolveMaintenanceAmount(f.maintenance_amount, defaultCharge) <= 0);
            if (candidates.Count == 0) return new GenerationOutcome(flats.Count, 0, existing.Count, 0, 0, withoutAmount, Array.Empty<long>());

            var bills = candidates.Select(f => new bill
            {
                society_id = societyId, flat_id = f.id, period = period,
                amount = ResolveMaintenanceAmount(f.maintenance_amount, defaultCharge),
                due_date = ResolveDueDate(period, maintConfig?.due_day_of_month ?? 1),
                status_code = BillStatusCodes.Unpaid, generated_by = userId,
                generated_at = DateTime.UtcNow, created_at = DateTime.UtcNow,
                is_deleted = false, source = source
            }).ToList();
            try
            {
                await using var tx = await _db.Database.BeginTransactionAsync();
                await _db.bills.AddRangeAsync(bills);
                await _db.SaveChangesAsync();
                await UseAdvancesAsync(societyId, bills.Select(b => b.flat_id).ToList());
                await tx.CommitAsync();
                return new GenerationOutcome(flats.Count, bills.Count, existing.Count, 0, bills.Sum(b => b.amount), withoutAmount, Array.Empty<long>());
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                foreach (var entry in _db.ChangeTracker.Entries<bill>().Where(e => e.State == EntityState.Added).ToList()) entry.State = EntityState.Detached;
                var nowExisting = await _db.bills.Where(b => b.society_id == societyId && b.period == period && !b.is_deleted).Select(b => b.flat_id).ToHashSetAsync();
                var missing = candidates.Select(f => f.id).Where(id => !nowExisting.Contains(id)).ToArray();
                return new GenerationOutcome(flats.Count, 0, nowExisting.Count(activeIds.Contains), missing.Length, 0, withoutAmount, missing);
            }
        }

        /// <summary>
        /// When a flat gets a new bill, uses any money it paid ahead: oldest unpaid bill first,
        /// and whatever is left stays as advance. Runs inside the bill-creation transaction.
        /// </summary>
        private async Task UseAdvancesAsync(long societyId, IReadOnlyCollection<long> flatIds)
        {
            var advances = _db.maintenance_payments.AsNoTracking()
                .Where(p => p.society_id == societyId && p.flat_id != null && flatIds.Contains(p.flat_id.Value)
                         && p.bill_id == null && p.adjustment_id == null && p.category == "maintenance"
                         && !p.is_deleted && p.reversed_at == null);

            var flatsWithAdvance = await advances.Select(p => p.flat_id!.Value).Distinct().OrderBy(id => id).ToListAsync();

            foreach (var flatId in flatsWithAdvance)
            {
                // Same lock the payment screens take, so a payment can't change the flat midway.
                await _db.Database.ExecuteSqlRawAsync(SqlQueries.LockFlatById,
                    new NpgsqlParameter("FlatId", flatId), new NpgsqlParameter("SocietyId", societyId));

                // Oldest money on top of the stack; a part-used advance goes back on top.
                var unused = new Stack<(long Id, decimal Amount, string? Key)>(
                    (await advances.Where(p => p.flat_id == flatId)
                        .OrderByDescending(p => p.payment_date).ThenByDescending(p => p.id)
                        .Select(p => new { p.id, p.amount, p.idempotency_key })
                        .ToListAsync())
                    .Select(p => (p.id, p.amount, p.idempotency_key)));

                var unpaidBills = await _db.bills.AsNoTracking()
                    .Where(b => b.flat_id == flatId && !b.is_deleted
                             && b.status_code != BillStatusCodes.Cancelled && b.amount > (b.paid_amount ?? 0m))
                    .OrderBy(b => b.period)
                    .Select(b => new { b.id, Due = b.amount - (b.paid_amount ?? 0m) })
                    .ToListAsync();

                foreach (var bill in unpaidBills)
                {
                    var due = bill.Due;
                    while (due > 0 && unused.TryPop(out var advance))
                    {
                        var used = Math.Min(due, advance.Amount);
                        await _db.Database.ExecuteSqlRawAsync(SqlQueries.UseAdvanceForBill,
                            new NpgsqlParameter("BillId", bill.id),
                            new NpgsqlParameter("Amount", used),
                            new NpgsqlParameter("PaymentId", advance.Id));

                        if (advance.Amount > used)
                        {
                            var key = new NpgsqlParameter("IdempotencyKey", NpgsqlDbType.Text) { Value = (object?)advance.Key ?? DBNull.Value };
                            var restId = (await _db.Database.SqlQueryRaw<long>(SqlQueries.KeepRemainingAdvance,
                                new NpgsqlParameter("Amount", advance.Amount - used),
                                key,
                                new NpgsqlParameter("PaymentId", advance.Id)).ToListAsync()).Single();
                            unused.Push((restId, advance.Amount - used, advance.Key));
                        }
                        due -= used;
                    }

                    if (due < bill.Due)
                        await _db.Database.ExecuteSqlRawAsync(SqlQueries.RecalculateBillPayment,
                            new NpgsqlParameter("BillId", bill.id), new NpgsqlParameter("Now", DateTime.UtcNow));

                    if (unused.Count == 0)
                        break;
                }
            }
        }

        private static bool IsUniqueViolation(DbUpdateException exception) => exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation };

        private static decimal ResolveMaintenanceAmount(decimal flatAmount, decimal societyDefault) => flatAmount > 0 ? flatAmount : societyDefault;

        private static DateOnly ResolveDueDate(string period, int dueDay)
        {
            var parts = period.Split('-');
            var year = int.Parse(parts[0], CultureInfo.InvariantCulture);
            var month = int.Parse(parts[1], CultureInfo.InvariantCulture);
            return new DateOnly(year, month, Math.Clamp(dueDay, 1, DateTime.DaysInMonth(year, month)));
        }

        private static void ValidateBillingPeriod(string period, DateOnly onboardingDate)
        {
            if (!BillingPeriodPolicy.IsValid(period))
                throw new ValidationException("Billing period must use YYYY-MM format.");
            var firstPeriod = BillingPeriodPolicy.FirstPeriod(onboardingDate);
            if (string.CompareOrdinal(period, firstPeriod) < 0)
                throw new ValidationException($"Your first bills are for {MonthName(firstPeriod)}. Add unpaid amounts before that as old dues.");
            if (!BillingPeriodPolicy.IsAllowed(period, DateTimeOffset.UtcNow, onboardingDate))
                throw new ValidationException("Bills cannot be made for a future month.");
        }

        private static string MonthName(string period) =>
            DateTime.ParseExact(period, "yyyy-MM", CultureInfo.InvariantCulture).ToString("MMMM yyyy", CultureInfo.InvariantCulture);

        private async Task<DateOnly> GetOnboardingDateAsync(long societyId)
        {
            var onboardingDate = await _db.societies
                .AsNoTracking()
                .Where(s => s.id == societyId && !s.is_deleted)
                .Select(s => (DateOnly?)s.onboarding_date)
                .FirstOrDefaultAsync();

            if (onboardingDate is null)
                throw new NotFoundException("Society", societyId.ToString());

            return onboardingDate.Value;
        }

        public static string GetCurrentIndiaPeriod() => BillingPeriodPolicy.GetCurrentPeriod();

        private sealed record GenerationOutcome(int ActiveFlats, int Created, int Skipped, int Failed, decimal BilledAmount, int ZeroAmountBills, IReadOnlyList<long> MissingFlatIds);
    }
}
