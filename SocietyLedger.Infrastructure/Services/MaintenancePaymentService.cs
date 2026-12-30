using Microsoft.EntityFrameworkCore;
using Serilog;
using SocietyLedger.Application.DTOs.MaintenancePayment;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Infrastructure.Persistence.Contexts;
using SocietyLedger.Infrastructure.Services.Common;
using System.Data;
using System.Text.RegularExpressions;

namespace SocietyLedger.Infrastructure.Services
{
    public class MaintenancePaymentService : IMaintenancePaymentService
    {
        // Bill status codes sourced from BillStatusCodes (Domain.Constants) — single source of truth.

        private readonly IMaintenancePaymentRepository _maintenancePaymentRepo;
        private readonly IPaymentModeRepository _paymentModeRepo;
        private readonly IUserContext _userContext;
        private readonly AppDbContext _db;
        private readonly IDapperService _dapper;

        public MaintenancePaymentService(
            IMaintenancePaymentRepository maintenancePaymentRepo,
            IPaymentModeRepository paymentModeRepo,
            IUserContext userContext,
            AppDbContext db,
            IDapperService dapper)
        {
            _maintenancePaymentRepo = maintenancePaymentRepo;
            _paymentModeRepo = paymentModeRepo;
            _userContext = userContext;
            _db = db;
            _dapper = dapper;
        }

        // ------------------------------------------------------------------ //
        //  Payment allocation (current month first)                          //
        //                                                                      //
        //  Allocation order (all within a single RepeatableRead transaction):  //
        //    1. OpeningBalance adjustments  — oldest created_at first          //
        //    2. Monthly bills               — newest period first              //
        //    3. Remainder → advance row     — bill_id=NULL, adjustment_id=NULL //
        // ------------------------------------------------------------------ //

        /// <summary>
        /// Records a maintenance payment and allocates it: opening-balance adjustments first, then monthly bills (current month first), then advance.
        /// </summary>
        public async Task<MaintenancePaymentResponse> ProcessPaymentAsync(MaintenancePaymentRequest request, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            if (request.Amount <= 0)
                throw new ValidationException("Amount must be positive.");

            // Validate business date against the society's financial epoch.
            // This must happen before the Dapper transaction to keep error reporting clean.
            var onboardingDate = await GetOnboardingDateAsync(societyId);
            var paymentDateOnly = DateOnly.FromDateTime(request.PaymentDate);
            if (paymentDateOnly < onboardingDate)
                throw new ValidationException(
                    $"Payment date ({paymentDateOnly:yyyy-MM-dd}) cannot be earlier than " +
                    $"the society onboarding date ({onboardingDate:yyyy-MM-dd}).");

            var idempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey)
                ? Guid.NewGuid().ToString()
                : request.IdempotencyKey;

            var category = string.IsNullOrWhiteSpace(request.Category)
                ? "maintenance"
                : request.Category.Trim().ToLowerInvariant();
            if (category != "maintenance")
                return await ProcessOtherIncomeAsync(request, category, userId, societyId, idempotencyKey);

            if (request.Allocations is not null
                || request.OpeningBalanceAllocations is not null
                || request.AdvanceAmount.HasValue)
                return await ProcessExplicitPaymentAsync(request, userId, societyId, idempotencyKey);

            var (conn, tx) = await _dapper.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using (conn)
            await using (tx)
            {
                try
                {
                    // ── Step 1: Lock flat row ──
                    // Lock the flat first: payments for one flat run one at a time, so a double tap waits
                    // here and then finds the first payment in the idempotency check below.
                    var flat = await _dapper.QueryFirstOrDefaultAsync<FlatRow>(
                        conn, tx,
                        SqlQueries.LockFlatByPublicId,
                        new { FlatPublicId = request.FlatPublicId, SocietyId = societyId })
                        ?? throw new NotFoundException("Flat not found or does not belong to society.");

                    // ── Step 2: Idempotency check ─────────────────────────────────────────
                    var existing = await _dapper.QueryAsync<dynamic>(
                        conn, tx,
                        SqlQueries.CheckMaintenancePaymentIdempotency,
                        new { SocietyId = societyId, IdempotencyKey = idempotencyKey });

                    if (existing.Any())
                    {
                        var rows = (await _dapper.QueryAsync<dynamic>(
                            conn, tx,
                            SqlQueries.GetAllocationsByIdempotencyKey,
                            new { SocietyId = societyId, IdempotencyKey = idempotencyKey })).ToList();

                        if (rows.Count == 0)
                            throw new ConflictException("The idempotency key belongs to a reversed receipt and cannot be reused.");

                        // Bill allocations — rows where bill_public_id is populated.
                        var billAllocs = rows
                            .Where(r => r.bill_public_id != null)
                            .Select(r => new MaintenancePaymentAllocation((Guid)r.bill_public_id, (decimal)r.allocated_amount, (string?)r.period))
                            .ToList();

                        // Advance = rows where BOTH bill_id and adjustment_id are NULL.
                        var advance = rows
                            .Where(r => r.bill_id == null && r.adjustment_id == null)
                            .Sum(r => (decimal)r.allocated_amount);

                        var idempotentOutstanding = rows.Count > 0
                            ? (decimal?)rows[0].outstanding_after_payment
                            : null;

                        return new MaintenancePaymentResponse
                        {
                            ReceiptId = rows.FirstOrDefault()?.receipt_id,
                            CashReceived = request.Amount,
                            FlatPublicId = request.FlatPublicId,
                            Amount = request.Amount,
                            PaymentDate = request.PaymentDate,
                            ReferenceNumber = request.ReferenceNumber,
                            Notes = request.Notes,
                            TotalPaid = billAllocs.Sum(a => a.AllocatedAmount),
                            Allocations = billAllocs,
                            RemainingAdvance = advance,
                            OutstandingAfterPayment = idempotentOutstanding
                        };
                    }

                    // ── Step 3: Resolve payment mode (EF; outside lock scope) ─────────────
                    var paymentModeId = await _db.payment_modes
                        .Where(pm => pm.code == request.PaymentModeCode)
                        .Select(pm => pm.id)
                        .FirstOrDefaultAsync();
                    if (paymentModeId == 0)
                        throw new ValidationException($"Invalid payment mode code: {request.PaymentModeCode}");

                    var now = DateTime.UtcNow;
                    var receiptId = Guid.NewGuid();

                    var remaining = request.Amount;
                    var allocations = new List<MaintenancePaymentAllocation>();

                    // ── Step 4: Allocate to OpeningBalance adjustments (FIFO, oldest first) ──
                    var adjustments = (await _dapper.QueryAsync<AdjustmentRow>(
                        conn, tx,
                        SqlQueries.LockOpeningBalanceAdjustments,
                        new { FlatId = flat.id, SocietyId = societyId, EntryType = EntryTypeCodes.OpeningBalance })).ToList();

                    var obStartingBalance = adjustments.Sum(a => a.remaining_amount);
                    var totalOBAllocated = 0m;

                    foreach (var adj in adjustments)
                    {
                        if (remaining <= 0) break;

                        var allocation = Math.Min(adj.remaining_amount, remaining);
                        if (allocation <= 0) continue;

                        await _dapper.ExecuteAsync(
                            conn, tx,
                            SqlQueries.DeductAdjustmentRemainingAmount,
                            new { AdjustmentId = adj.id, Allocation = allocation, SocietyId = societyId });

                        await _dapper.ExecuteAsync(
                            conn, tx,
                            SqlQueries.InsertMaintenancePayment,
                            new
                            {
                                SocietyId = societyId,
                                FlatId = flat.id,
                                ReceiptId = receiptId,
                                BillId = (long?)null,
                                AdjustmentId = adj.id,
                                Amount = allocation,
                                PaymentDate = request.PaymentDate,
                                PaymentModeId = paymentModeId,
                                ReferenceNumber = request.ReferenceNumber,
                                ReceiptUrl = request.ReceiptUrl,
                                Notes = "Opening Balance Clearance",
                                RecordedBy = userId,
                                IdempotencyKey = idempotencyKey,
                                Now = now,
                                Category = request.Category ?? "maintenance"
                            });

                        totalOBAllocated += allocation;
                        remaining -= allocation;
                    }

                    // ── Step 5: Lock unpaid bills (newest period first) ──────────────
                    var bills = (await _dapper.QueryAsync<BillRow>(
                        conn, tx,
                        SqlQueries.LockUnpaidBillsByFlat,
                        new
                        {
                            FlatId = flat.id,
                            SocietyId = societyId,
                            PaymentPeriod = request.PaymentDate.ToString("yyyy-MM")
                        })).ToList();

                    var billsStartingOutstanding = bills.Sum(b => b.amount - b.paid_amount);

                    // ── Step 6: Allocate remaining amount to bills (current month first) ───────────────────
                    foreach (var bill in bills)
                    {
                        if (remaining <= 0) break;

                        var balance = bill.amount - bill.paid_amount;
                        var allocation = Math.Min(balance, remaining);
                        if (allocation <= 0) continue;

                        await _dapper.ExecuteAsync(
                            conn, tx,
                            SqlQueries.InsertMaintenancePayment,
                            new
                            {
                                SocietyId = societyId,
                                FlatId = flat.id,
                                ReceiptId = receiptId,
                                BillId = bill.id,
                                AdjustmentId = (long?)null,
                                Amount = allocation,
                                PaymentDate = request.PaymentDate,
                                PaymentModeId = paymentModeId,
                                ReferenceNumber = request.ReferenceNumber,
                                ReceiptUrl = request.ReceiptUrl,
                                Notes = request.Notes,
                                RecordedBy = userId,
                                IdempotencyKey = idempotencyKey,
                                Now = now,
                                Category = request.Category ?? "maintenance"
                            });

                        await _dapper.ExecuteAsync(
                            conn, tx,
                            SqlQueries.RecalculateBillPayment,
                            new { BillId = bill.id, Now = now });

                        allocations.Add(new MaintenancePaymentAllocation(bill.public_id, allocation, bill.period));
                        remaining -= allocation;
                    }

                    // ── Step 7: If remaining > 0, record as advance ───────────────────────
                    if (remaining > 0)
                    {
                        await _dapper.ExecuteAsync(
                            conn, tx,
                            SqlQueries.InsertMaintenancePayment,
                            new
                            {
                                SocietyId = societyId,
                                FlatId = flat.id,
                                ReceiptId = receiptId,
                                BillId = (long?)null,
                                AdjustmentId = (long?)null,
                                Amount = remaining,
                                PaymentDate = request.PaymentDate,
                                PaymentModeId = paymentModeId,
                                ReferenceNumber = request.ReferenceNumber,
                                ReceiptUrl = request.ReceiptUrl,
                                Notes = "Advance Payment",
                                RecordedBy = userId,
                                IdempotencyKey = idempotencyKey,
                                Now = now,
                                Category = request.Category ?? "maintenance"
                            });
                    }

                    // ── Step 8: Snapshot outstanding and stamp all rows for this payment ─
                    var totalBillsAllocated = allocations.Sum(a => a.AllocatedAmount);
                    var outstandingAfterPayment = (obStartingBalance - totalOBAllocated)
                                                 + (billsStartingOutstanding - totalBillsAllocated)
                                                 - remaining; // remaining is the advance (0 when fully absorbed)

                    await _dapper.ExecuteAsync(
                        conn, tx,
                        SqlQueries.UpdateOutstandingAfterPayment,
                        new { SocietyId = societyId, ReceiptId = receiptId, OutstandingAfterPayment = outstandingAfterPayment });

                    // ── Step 9: Commit ────────────────────────────────────────────────────
                    await tx.CommitAsync();

                    // #1 — Inform the caller when all bills are already paid and
                    //        the full amount was recorded as advance credit.
                    var paymentMessage = allocations.Count == 0 && remaining > 0
                        ? $"No outstanding bills found. \u20b9{remaining:N2} has been recorded as advance credit."
                        : null;

                    return new MaintenancePaymentResponse
                    {
                        ReceiptId = receiptId,
                        CashReceived = request.Amount,
                        FlatPublicId = flat.public_id,
                        Amount = request.Amount,
                        PaymentDate = request.PaymentDate,
                        ReferenceNumber = request.ReferenceNumber,
                        Notes = request.Notes,
                        TotalPaid = allocations.Sum(a => a.AllocatedAmount),
                        Allocations = allocations,
                        RemainingAdvance = remaining,
                        Message = paymentMessage,
                        OutstandingAfterPayment = outstandingAfterPayment
                    };
                }
                catch (Exception ex)
                {
                    await tx.RollbackAsync();
                    Log.Error(ex, "Error processing maintenance payment");
                    throw;
                }
            }
        }

        private async Task<MaintenancePaymentResponse> ProcessOtherIncomeAsync(
            MaintenancePaymentRequest request,
            string category,
            long userId,
            long societyId,
            string idempotencyKey)
        {
            if (request.FlatPublicId == Guid.Empty)
                throw new ValidationException("Select a flat for flat-linked income. Society-level income is not supported by the current payment schema.");

            var paymentModeId = await _db.payment_modes
                .Where(pm => pm.code == request.PaymentModeCode)
                .Select(pm => pm.id)
                .FirstOrDefaultAsync();
            if (paymentModeId == 0)
                throw new ValidationException($"Invalid payment mode code: {request.PaymentModeCode}");

            var (conn, tx) = await _dapper.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using (conn)
            await using (tx)
            {
                try
                {
                    // Lock before the duplicate check, so a double tap is saved once.
                    var flat = await _dapper.QueryFirstOrDefaultAsync<FlatRow>(conn, tx,
                        SqlQueries.LockFlatByPublicId,
                        new { FlatPublicId = request.FlatPublicId, SocietyId = societyId })
                        ?? throw new NotFoundException("Flat not found or does not belong to society.");

                    var existing = (await _dapper.QueryAsync<dynamic>(conn, tx,
                        SqlQueries.CheckMaintenancePaymentIdempotency,
                        new { SocietyId = societyId, IdempotencyKey = idempotencyKey })).ToList();
                    if (existing.Count > 0)
                    {
                        var existingReceiptId = (Guid)existing[0].receipt_id;
                        await tx.CommitAsync();
                        return new MaintenancePaymentResponse
                        {
                            ReceiptId = existingReceiptId,
                            FlatPublicId = request.FlatPublicId,
                            Amount = request.Amount,
                            CashReceived = request.Amount,
                            PaymentDate = request.PaymentDate,
                            ReferenceNumber = request.ReferenceNumber,
                            Notes = request.Notes,
                            Category = category
                        };
                    }

                    var receiptId = Guid.NewGuid();
                    await _dapper.ExecuteAsync(conn, tx, SqlQueries.InsertMaintenancePayment,
                        new
                        {
                            SocietyId = societyId,
                            FlatId = flat.id,
                            ReceiptId = receiptId,
                            BillId = (long?)null,
                            AdjustmentId = (long?)null,
                            Amount = request.Amount,
                            PaymentDate = request.PaymentDate,
                            PaymentModeId = paymentModeId,
                            ReferenceNumber = request.ReferenceNumber,
                            ReceiptUrl = request.ReceiptUrl,
                            Notes = request.Notes,
                            RecordedBy = userId,
                            IdempotencyKey = idempotencyKey,
                            Now = DateTime.UtcNow,
                            Category = category
                        });

                    await tx.CommitAsync();
                    return new MaintenancePaymentResponse
                    {
                        ReceiptId = receiptId,
                        FlatPublicId = flat.public_id,
                        Amount = request.Amount,
                        CashReceived = request.Amount,
                        PaymentDate = request.PaymentDate,
                        ReferenceNumber = request.ReferenceNumber,
                        Notes = request.Notes,
                        Category = category
                    };
                }
                catch
                {
                    await tx.RollbackAsync();
                    throw;
                }
            }
        }

        private async Task<MaintenancePaymentResponse> ProcessExplicitPaymentAsync(
            MaintenancePaymentRequest request,
            long userId,
            long societyId,
            string idempotencyKey)
        {
            var paymentModeId = await _db.payment_modes
                .Where(pm => pm.code == request.PaymentModeCode)
                .Select(pm => pm.id)
                .FirstOrDefaultAsync();
            if (paymentModeId == 0)
                throw new ValidationException($"Invalid payment mode code: {request.PaymentModeCode}");

            var billsRequested = request.Allocations ?? [];
            var adjustmentsRequested = request.OpeningBalanceAllocations ?? [];
            var advance = request.AdvanceAmount ?? 0m;
            if (request.Amount <= 0 || advance < 0 || billsRequested.Any(x => x.Amount <= 0) || adjustmentsRequested.Any(x => x.Amount <= 0))
                throw new ValidationException("Receipt and allocation amounts must be positive.");
            if (billsRequested.GroupBy(x => x.BillPublicId).Any(g => g.Count() > 1))
                throw new ValidationException("A bill may appear only once in a receipt allocation.");
            if (decimal.Round(billsRequested.Sum(x => x.Amount) + adjustmentsRequested.Sum(x => x.Amount) + advance, 2) != decimal.Round(request.Amount, 2))
                throw new ValidationException("Receipt amount must equal bill allocations plus opening-balance allocations plus advance.");

            var (conn, tx) = await _dapper.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using (conn)
            await using (tx)
            {
                try
                {
                    // Lock before the duplicate check, so a double tap is saved once.
                    var flat = await _dapper.QueryFirstOrDefaultAsync<FlatRow>(conn, tx, SqlQueries.LockFlatByPublicId,
                        new { FlatPublicId = request.FlatPublicId, SocietyId = societyId })
                        ?? throw new NotFoundException("Flat not found or does not belong to society.");

                    var existing = await _dapper.QueryAsync<dynamic>(conn, tx,
                        SqlQueries.CheckMaintenancePaymentIdempotency,
                        new { SocietyId = societyId, IdempotencyKey = idempotencyKey });
                    if (existing.Any())
                    {
                        var rows = (await _dapper.QueryAsync<dynamic>(conn, tx,
                            SqlQueries.GetAllocationsByIdempotencyKey,
                            new { SocietyId = societyId, IdempotencyKey = idempotencyKey })).ToList();
                        if (rows.Count == 0 || (long)rows[0].flat_id != flat.id)
                            throw new ConflictException("The idempotency key is already associated with another flat.");
                        var billAllocs = rows.Where(r => r.bill_public_id != null)
                            .Select(r => new MaintenancePaymentAllocation((Guid)r.bill_public_id, (decimal)r.allocated_amount, (string?)r.period)).ToList();
                        return new MaintenancePaymentResponse
                        {
                            ReceiptId = rows[0].receipt_id,
                            FlatPublicId = request.FlatPublicId,
                            Amount = request.Amount,
                            CashReceived = request.Amount,
                            PaymentDate = request.PaymentDate,
                            ReferenceNumber = request.ReferenceNumber,
                            Notes = request.Notes,
                            TotalPaid = billAllocs.Sum(a => a.AllocatedAmount),
                            Allocations = billAllocs,
                            RemainingAdvance = rows.Where(r => r.bill_id == null && r.adjustment_id == null).Sum(r => (decimal)r.allocated_amount),
                            OutstandingAfterPayment = rows[0].outstanding_after_payment
                        };
                    }

                    var receiptId = Guid.NewGuid();
                    var now = DateTime.UtcNow;

                    var adjustments = (await _dapper.QueryAsync<AdjustmentRow>(conn, tx,
                        SqlQueries.LockSelectedOpeningAdjustments,
                        new
                        {
                            FlatId = flat.id,
                            SocietyId = societyId,
                            EntryType = EntryTypeCodes.OpeningBalance,
                            AdjustmentPublicIds = adjustmentsRequested.Select(x => x.AdjustmentPublicId).ToArray()
                        })).ToList();
                    if (adjustments.Count != adjustmentsRequested.Count)
                        throw new ValidationException("One or more opening-balance adjustments are invalid or do not belong to this flat.");
                    var adjustmentMap = adjustments.ToDictionary(x => x.public_id);
                    var openingStarting = adjustments.Sum(x => x.remaining_amount);
                    var openingAllocated = 0m;

                    var bills = (await _dapper.QueryAsync<BillRow>(conn, tx,
                        SqlQueries.LockSelectedBillsByPublicIds,
                        new
                        {
                            FlatId = flat.id,
                            SocietyId = societyId,
                            BillPublicIds = billsRequested.Select(x => x.BillPublicId).ToArray()
                        })).ToList();
                    if (bills.Count != billsRequested.Count)
                        throw new ValidationException("One or more bills are invalid, deleted, or do not belong to this flat.");
                    var paymentPeriod = request.PaymentDate.ToString("yyyy-MM");
                    if (bills.Any(b => string.CompareOrdinal(b.period, paymentPeriod) > 0))
                        throw new ValidationException("A payment cannot be allocated directly to a future bill. Record the remaining amount as advance.");
                    var billMap = bills.ToDictionary(x => x.public_id);
                    var billsStarting = bills.Sum(x => Math.Max(0, x.amount - x.paid_amount));

                    foreach (var item in adjustmentsRequested)
                    {
                        var adjustment = adjustmentMap[item.AdjustmentPublicId];
                        if (item.Amount > adjustment.remaining_amount)
                            throw new ValidationException("Opening-balance allocation exceeds the remaining adjustment.");
                        await _dapper.ExecuteAsync(conn, tx, SqlQueries.DeductAdjustmentRemainingAmount,
                            new { AdjustmentId = adjustment.id, Allocation = item.Amount, SocietyId = societyId });
                        await _dapper.ExecuteAsync(conn, tx, SqlQueries.InsertMaintenancePayment,
                            new
                            {
                                SocietyId = societyId,
                                FlatId = flat.id,
                                ReceiptId = receiptId,
                                BillId = (long?)null,
                                AdjustmentId = adjustment.id,
                                Amount = item.Amount,
                                PaymentDate = request.PaymentDate,
                                PaymentModeId = paymentModeId,
                                ReferenceNumber = request.ReferenceNumber,
                                ReceiptUrl = request.ReceiptUrl,
                                Notes = "Opening Balance Clearance",
                                RecordedBy = userId,
                                IdempotencyKey = idempotencyKey,
                                Now = now,
                                Category = request.Category ?? "maintenance"
                            });
                        openingAllocated += item.Amount;
                    }

                    var billAllocations = new List<MaintenancePaymentAllocation>();
                    var billsAllocated = 0m;
                    foreach (var item in billsRequested)
                    {
                        var bill = billMap[item.BillPublicId];
                        var available = Math.Max(0, bill.amount - bill.paid_amount);
                        if (item.Amount > available)
                            throw new ValidationException($"Allocation exceeds the remaining balance for bill {bill.period}.");
                        await _dapper.ExecuteAsync(conn, tx, SqlQueries.InsertMaintenancePayment,
                            new
                            {
                                SocietyId = societyId,
                                FlatId = flat.id,
                                ReceiptId = receiptId,
                                BillId = bill.id,
                                AdjustmentId = (long?)null,
                                Amount = item.Amount,
                                PaymentDate = request.PaymentDate,
                                PaymentModeId = paymentModeId,
                                ReferenceNumber = request.ReferenceNumber,
                                ReceiptUrl = request.ReceiptUrl,
                                Notes = request.Notes,
                                RecordedBy = userId,
                                IdempotencyKey = idempotencyKey,
                                Now = now,
                                Category = request.Category ?? "maintenance"
                            });
                        await _dapper.ExecuteAsync(conn, tx, SqlQueries.RecalculateBillPayment,
                            new { BillId = bill.id, Now = now });
                        billAllocations.Add(new MaintenancePaymentAllocation(bill.public_id, item.Amount, bill.period));
                        billsAllocated += item.Amount;
                    }

                    if (advance > 0)
                    {
                        await _dapper.ExecuteAsync(conn, tx, SqlQueries.InsertMaintenancePayment,
                            new
                            {
                                SocietyId = societyId,
                                FlatId = flat.id,
                                ReceiptId = receiptId,
                                BillId = (long?)null,
                                AdjustmentId = (long?)null,
                                Amount = advance,
                                PaymentDate = request.PaymentDate,
                                PaymentModeId = paymentModeId,
                                ReferenceNumber = request.ReferenceNumber,
                                ReceiptUrl = request.ReceiptUrl,
                                Notes = "Advance Payment",
                                RecordedBy = userId,
                                IdempotencyKey = idempotencyKey,
                                Now = now,
                                Category = request.Category ?? "maintenance"
                            });
                    }

                    var outstandingAfter = (openingStarting - openingAllocated) + (billsStarting - billsAllocated) - advance;
                    await _dapper.ExecuteAsync(conn, tx, SqlQueries.UpdateOutstandingAfterPayment,
                        new { SocietyId = societyId, ReceiptId = receiptId, OutstandingAfterPayment = outstandingAfter });
                    await tx.CommitAsync();

                    return new MaintenancePaymentResponse
                    {
                        ReceiptId = receiptId,
                        FlatPublicId = flat.public_id,
                        Amount = request.Amount,
                        CashReceived = request.Amount,
                        PaymentDate = request.PaymentDate,
                        ReferenceNumber = request.ReferenceNumber,
                        Notes = request.Notes,
                        TotalPaid = billsAllocated,
                        Allocations = billAllocations,
                        RemainingAdvance = advance,
                        OutstandingAfterPayment = outstandingAfter
                    };
                }
                catch
                {
                    await tx.RollbackAsync();
                    throw;
                }
            }
        }

        // ------------------------------------------------------------------ //
        //  Remaining interface methods                                         //
        // ------------------------------------------------------------------ //

        /// <summary>
        /// Allocates a maintenance payment using an idempotency key.
        /// </summary>
        public async Task<MaintenancePaymentResponse> AllocateMaintenancePaymentAsync(long userId, CreateMaintenancePaymentRequest request, string idempotencyKey)
        {
            var req = new MaintenancePaymentRequest(
                request.FlatPublicId,
                request.Amount,
                request.PaymentDate,
                request.PaymentModeCode,
                request.ReferenceNumber,
                request.ReceiptUrl,
                request.Notes,
                idempotencyKey,
                request.Allocations,
                request.OpeningBalanceAllocations,
                request.AdvanceAmount,
                request.Category);
            return await ProcessPaymentAsync(req, userId);
        }

        /// <summary>
        /// Creates a maintenance payment with a new idempotency key.
        /// </summary>
        public async Task<MaintenancePaymentResponse> CreateMaintenancePaymentAsync(long userId, CreateMaintenancePaymentRequest request)
        {
            return await AllocateMaintenancePaymentAsync(userId, request, Guid.NewGuid().ToString());
        }

        /// <summary>
        /// Retrieves a maintenance payment by public ID.
        /// </summary>
        public async Task<MaintenancePaymentResponse> GetMaintenancePaymentAsync(Guid publicId, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var payment = await _maintenancePaymentRepo.GetByPublicIdAsync(publicId, societyId)
                ?? throw new NotFoundException("Maintenance payment", publicId.ToString());

            var response = MapToResponse(payment);
            var receiptTotal = await _db.maintenance_payments
                .Where(p => p.society_id == societyId && p.receipt_id == payment.ReceiptId && !p.is_deleted)
                .SumAsync(p => (decimal?)p.amount) ?? payment.Amount;
            return response with { CashReceived = receiptTotal };
        }

        /// <summary>
        /// Retrieves all maintenance payments for a society.
        /// </summary>
        public async Task<IEnumerable<MaintenancePaymentResponse>> GetMaintenancePaymentsBySocietyAsync(long userId, string? period = null)
        {
            if (!string.IsNullOrWhiteSpace(period) && !Regex.IsMatch(period, @"^\d{4}-\d{2}$"))
                throw new ValidationException("Period format must be yyyy-MM (e.g., 2026-02)");

            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var payments = await _maintenancePaymentRepo.GetBySocietyIdAsync(societyId, period);
            return payments.Select(MapToResponse);
        }

        /// <summary>
        /// Retrieves all maintenance payments for a society (paginated).
        /// </summary>
        public async Task<IEnumerable<MaintenancePaymentResponse>> GetMaintenancePaymentsBySocietyAsync(long userId, string? period, int page, int pageSize)
        {
            if (!string.IsNullOrWhiteSpace(period) && !Regex.IsMatch(period, @"^\d{4}-\d{2}$"))
                throw new ValidationException("Period format must be yyyy-MM (e.g., 2026-02)");

            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var payments = await _maintenancePaymentRepo.GetBySocietyIdAsync(societyId, period, page, pageSize);
            return payments.Select(MapToResponse);
        }

        /// <summary>
        /// Retrieves all income payments for a society (paginated).
        /// </summary>
        public async Task<IEnumerable<MaintenancePaymentResponse>> GetIncomePaymentsBySocietyAsync(
            long userId, string? period, int page, int pageSize, string? category)
        {
            var payments = await GetMaintenancePaymentsBySocietyAsync(userId, period, page, pageSize);
            if (string.IsNullOrWhiteSpace(category))
                return payments;

            return payments.Where(p =>
                string.Equals(p.Category, category, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Retrieves all maintenance payments for a specific flat.
        /// </summary>
        public async Task<IEnumerable<MaintenancePaymentResponse>> GetMaintenancePaymentsByFlatAsync(Guid flatPublicId, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var payments = await _maintenancePaymentRepo.GetByFlatPublicIdAsync(flatPublicId, societyId);
            return payments.Select(MapToResponse);
        }

        /// <summary>
        /// Updates a maintenance payment, blocking edits on fully-settled bills.
        /// </summary>
        public async Task<MaintenancePaymentResponse> UpdateMaintenancePaymentAsync(Guid publicId, long userId, UpdateMaintenancePaymentRequest request)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);

            var payment = await _db.maintenance_payments
                .FirstOrDefaultAsync(p => p.public_id == publicId
                                       && p.society_id == societyId
                                       && !p.is_deleted
                                       && p.reversed_at == null)
                ?? throw new NotFoundException("Maintenance payment", publicId.ToString());

            if (request.Amount.HasValue && request.Amount.Value != payment.amount)
                throw new ConflictException("Allocated receipt amounts cannot be edited. Reverse the whole receipt and re-record it instead.");

            // #10 — Block amount edits on payments that have fully settled a bill.
            //        Editing the amount would corrupt the bill's paid_amount and status.
            if (request.Amount.HasValue && request.Amount.Value != payment.amount && payment.bill_id.HasValue)
            {
                var linkedBill = await _db.bills
                    .AsNoTracking()
                    .FirstOrDefaultAsync(b => b.id == payment.bill_id.Value && !b.is_deleted);

                if (linkedBill != null && linkedBill.status_code == BillStatusCodes.Paid)
                    throw new ConflictException(
                        "Amount cannot be edited — this payment has fully settled a bill. Delete and re-record instead.");
            }

            if (request.Amount.HasValue) payment.amount = request.Amount.Value;

            if (request.PaymentDate.HasValue)
            {
                var onboardingDate = await GetOnboardingDateAsync(societyId);
                var paymentDateOnly = DateOnly.FromDateTime(request.PaymentDate.Value);
                if (paymentDateOnly < onboardingDate)
                    throw new ValidationException(
                        $"Payment date ({paymentDateOnly:yyyy-MM-dd}) cannot be earlier than " +
                        $"the society onboarding date ({onboardingDate:yyyy-MM-dd}).");

                payment.payment_date = request.PaymentDate.Value;
            }
            if (request.ReferenceNumber != null) payment.reference_number = request.ReferenceNumber;
            if (request.ReceiptUrl != null) payment.receipt_url = request.ReceiptUrl;
            if (request.Notes != null) payment.notes = request.Notes;

            if (request.PaymentModeCode != null)
            {
                var mode = await _db.payment_modes
                    .AsNoTracking()
                    .FirstOrDefaultAsync(pm => pm.code == request.PaymentModeCode)
                    ?? throw new NotFoundException("Payment mode", request.PaymentModeCode);
                payment.payment_mode_id = mode.id;
            }

            await _db.SaveChangesAsync();

            var updated = await _maintenancePaymentRepo.GetByPublicIdAsync(publicId, societyId)
                ?? throw new InvalidOperationException("Failed to reload updated payment.");
            return MapToResponse(updated);
        }

        /// <summary>
        /// Deletes a maintenance payment and recalculates linked bill's paid amount and status.
        /// </summary>
        public async Task DeleteMaintenancePaymentAsync(Guid publicId, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);

            // Load the raw EF entity first to capture bill_id before soft-delete.
            var paymentEntity = await _db.maintenance_payments
                .FirstOrDefaultAsync(p => p.public_id == publicId
                                       && p.society_id == societyId
                                       && !p.is_deleted)
                ?? throw new NotFoundException("Maintenance payment", publicId.ToString());

            var receiptId = paymentEntity.receipt_id;

            // Soft-delete the payment.
            var (conn, tx) = await _dapper.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using (conn)
            await using (tx)
            {
                try
                {
                    // Same flat lock as payments, so an undo and a new payment never mix.
                    await _dapper.QueryFirstOrDefaultAsync<long>(conn, tx, SqlQueries.LockFlatById,
                        new { FlatId = paymentEntity.flat_id, SocietyId = societyId });

                    var rows = (await _dapper.QueryAsync<ReceiptRow>(conn, tx, SqlQueries.ReceiptRows,
                        new { SocietyId = societyId, ReceiptId = receiptId })).ToList();
                    if (rows.Count == 0)
                        throw new ConflictException("This receipt has already been reversed.");

                    foreach (var adjustment in rows.Where(x => x.adjustment_id.HasValue).GroupBy(x => x.adjustment_id!.Value))
                        await _dapper.ExecuteAsync(conn, tx, SqlQueries.RestoreAdjustment,
                            new { AdjustmentId = adjustment.Key, Amount = adjustment.Sum(x => x.amount), SocietyId = societyId });

                    await _dapper.ExecuteAsync(conn, tx, SqlQueries.ReverseReceiptRows,
                        new
                        {
                            SocietyId = societyId,
                            ReceiptId = receiptId,
                            UserId = userId,
                            Reason = "Whole receipt reversal",
                            Now = DateTime.UtcNow
                        });

                    foreach (var billId in rows.Where(x => x.bill_id.HasValue).Select(x => x.bill_id!.Value).Distinct())
                        await _dapper.ExecuteAsync(conn, tx, SqlQueries.RecalculateBillPayment,
                            new { BillId = billId, Now = DateTime.UtcNow });

                    await tx.CommitAsync();
                }
                catch
                {
                    await tx.RollbackAsync();
                    throw;
                }
            }

            // #2 — Reverse the bill's paid_amount and status now that this payment is removed.
        }

        /// <summary>
        /// Returns all payment modes.
        /// </summary>
        public async Task<IEnumerable<PaymentModeResponse>> GetPaymentModesAsync()
        {
            var modes = await _paymentModeRepo.GetAllAsync();
            return modes.Select(m => new PaymentModeResponse(m.Code, m.DisplayName));
        }

        /// <summary>
        /// Returns maintenance summary for a given period.
        /// </summary>
        public async Task<MaintenanceSummaryResponse> GetMaintenanceSummaryAsync(long userId, string period)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            if (string.IsNullOrEmpty(period) ||
                !Regex.IsMatch(period, @"^\d{4}-\d{2}$"))
                throw new ValidationException("Period format must be yyyy-MM (e.g., 2026-02)");

            var param = new { SocietyId = societyId, Period = period };
            var obParam = new { SocietyId = societyId, EntryType = EntryTypeCodes.OpeningBalance };

            // Run all four summary queries independently — simple, index-friendly, no subqueries.
            var totalCharges = await _dapper.QueryFirstOrDefaultAsync<decimal>(SqlQueries.SummaryTotalCharges, param);
            var totalCollected = await _dapper.QueryFirstOrDefaultAsync<decimal>(SqlQueries.SummaryTotalCollected, param);
            var billOutstanding = await _dapper.QueryFirstOrDefaultAsync<decimal>(SqlQueries.SummaryBillOutstanding, param);
            var obRemaining = await _dapper.QueryFirstOrDefaultAsync<decimal>(SqlQueries.SummaryOpeningBalanceRemaining, obParam);

            var totalOutstanding = billOutstanding + obRemaining;
            var collectionPercentage = totalCharges > 0
                ? Math.Round(totalCollected / totalCharges * 100, 2)
                : 0m;

            return new MaintenanceSummaryResponse(
                TotalCharges: totalCharges,
                TotalCollected: totalCollected,
                BillOutstanding: billOutstanding,
                OpeningBalanceRemaining: obRemaining,
                TotalOutstanding: totalOutstanding,
                CollectionPercentage: collectionPercentage);
        }


        // ------------------------------------------------------------------ //
        //  Private helpers                                                     //
        // ------------------------------------------------------------------ //

        private static MaintenancePaymentResponse MapToResponse(MaintenancePaymentEntity p) => new()
        {
            PublicId = p.PublicId,
            ReceiptId = p.ReceiptId,
            SocietyPublicId = p.SocietyPublicId,
            FlatPublicId = p.FlatPublicId,
            FlatNumber = p.FlatNumber,
            Amount = p.Amount,
            CashReceived = p.CashReceived > 0 ? p.CashReceived : p.Amount,
            PaymentDate = p.PaymentDate,
            PaymentModeName = p.PaymentModeName ?? string.Empty,
            ReferenceNumber = p.ReferenceNumber,
            ReceiptUrl = p.ReceiptUrl,
            Notes = p.Notes,
            Category = p.Category,
            RecordedByName = p.RecordedByName,
            CreatedAt = p.CreatedAt,
            Allocations = p.BillPublicId.HasValue
                ? [new MaintenancePaymentAllocation(p.BillPublicId.Value, p.Amount, p.Period)]
                : [],
            OutstandingAfterPayment = p.OutstandingAfterPayment,
            IsReversed = p.ReversedAt.HasValue
        };

        /// <summary>
        /// Returns the society's onboarding date. Used to reject payment dates that
        /// fall before the society's financial epoch.
        /// </summary>
        private async Task<DateOnly> GetOnboardingDateAsync(long societyId)
        {
            var date = await _db.societies
                .AsNoTracking()
                .Where(s => s.id == societyId && !s.is_deleted)
                .Select(s => (DateOnly?)s.onboarding_date)
                .FirstOrDefaultAsync();

            if (date is null)
                throw new NotFoundException("Society", societyId.ToString());

            return date.Value;
        }

        // ── Dapper-only projection types (not tracked by EF Core) ──────────

        private sealed record FlatRow(long id, Guid public_id, string flat_no, long society_id);

        private sealed class AdjustmentRow
        {
            public long id { get; init; }
            public Guid public_id { get; init; }
            public decimal remaining_amount { get; init; }
        }

        private sealed class BillRow
        {
            public long id { get; init; }
            public Guid public_id { get; init; }
            public decimal amount { get; init; }
            public decimal paid_amount { get; init; } // must match the SQL column name: Dapper does not map underscores
            public string status_code { get; init; } = string.Empty;
            public string period { get; init; } = string.Empty;
        }

        private sealed class ReceiptRow
        {
            public long id { get; init; }
            public long? bill_id { get; init; }
            public long? adjustment_id { get; init; }
            public decimal amount { get; init; }
        }
    }
}
