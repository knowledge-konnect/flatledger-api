using SocietyLedger.Application.DTOs.Billing;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SocietyLedger.Application.DTOs.MaintenancePayment;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Infrastructure.Persistence.Contexts;
using SocietyLedger.Infrastructure.Persistence.Entities;
using SocietyLedger.Infrastructure.Services.Common;
using System.Data;
using System.Text.RegularExpressions;

namespace SocietyLedger.Infrastructure.Services
{
    public class MaintenancePaymentService : IMaintenancePaymentService
    {
        private const string Maintenance = "maintenance";
        private const string OldDuesNote = "Opening Balance Clearance";
        private const string AdvanceNote = "Advance Payment";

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
        //  Saving a payment                                                    //
        //                                                                      //
        //  1. Lock the flat, so its payments are saved one at a time.          //
        //  2. If this request was already saved (double tap), return it.       //
        //  3. Split the money: old dues, then the oldest bills, then advance.  //
        //     The website may send its own split; other income is not split.    //
        //  4. Save one row per part, all under one receipt id.                 //
        // ------------------------------------------------------------------ //

        /// <summary>Saves money received from a flat, for maintenance or other income.</summary>
        public async Task<MaintenancePaymentResponse> ProcessPaymentAsync(MaintenancePaymentRequest request, long userId)
        {
            if (request.Amount <= 0)
                throw new ValidationException("Amount must be positive.");

            var societyId = await _userContext.GetSocietyIdAsync(userId);
            await CheckNotBeforeOnboardingAsync(societyId, request.PaymentDate);
            SocietyAccounts.CheckStarted(await _db.HasStartedAsync(societyId));

            var category = string.IsNullOrWhiteSpace(request.Category) ? Maintenance : request.Category.Trim().ToLowerInvariant();
            var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? Guid.NewGuid().ToString() : request.IdempotencyKey;
            var paymentModeId = await GetPaymentModeIdAsync(request.PaymentModeCode);

            var (conn, tx) = await _dapper.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using (conn)
            await using (tx)
            {
                var saved = await SaveAsync(conn, tx, request, societyId, userId, category, key, paymentModeId);
                await tx.CommitAsync();
                return saved;
            }
        }

        /// <summary>Saves the maintenance of many flats together: all of them, or none when one can't be saved.</summary>
        public async Task<IReadOnlyList<MaintenancePaymentResponse>> ProcessManyAsync(ManyPaymentsRequest request, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            await CheckNotBeforeOnboardingAsync(societyId, request.PaymentDate);
            SocietyAccounts.CheckStarted(await _db.HasStartedAsync(societyId));

            var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? Guid.NewGuid().ToString() : request.IdempotencyKey;
            var paymentModeId = await GetPaymentModeIdAsync(request.PaymentModeCode);
            var saved = new List<MaintenancePaymentResponse>();
            var addedBefore = new List<string>();

            var (conn, tx) = await _dapper.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using (conn)
            await using (tx)
            {
                // All flats are locked first and in one order, so two people saving together never block each other.
                var flats = (await _dapper.QueryAsync<FlatRow>(conn, tx, SqlQueries.LockFlatsByPublicIds,
                    new { FlatPublicIds = request.Flats.Select(f => f.FlatPublicId).ToArray(), SocietyId = societyId }))
                    .ToDictionary(f => f.public_id);
                if (flats.Count != request.Flats.Count)
                    throw new NotFoundException("flat");

                foreach (var flat in request.Flats)
                {
                    var payment = new MaintenancePaymentRequest(flat.FlatPublicId, flat.Amount, request.PaymentDate, request.PaymentModeCode,
                        ReferenceNumber: null, ReceiptUrl: null, Notes: null, AllowDuplicate: request.AllowDuplicate);
                    try
                    {
                        saved.Add(await SaveAsync(conn, tx, payment, societyId, userId, Maintenance, $"{key}:{flat.FlatPublicId}", paymentModeId));
                    }
                    catch (PossibleDuplicateException)
                    {
                        addedBefore.Add(flats[flat.FlatPublicId].flat_no);
                    }
                }

                if (addedBefore.Count > 0)
                    throw new PossibleDuplicateException(
                        $"The same amount is already added on this date for flat {string.Join(", ", addedBefore)}.");

                await tx.CommitAsync();
                return saved;
            }
        }

        /// <summary>Saves one payment inside the caller's transaction.</summary>
        private async Task<MaintenancePaymentResponse> SaveAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
            MaintenancePaymentRequest request, long societyId, long userId, string category, string key, short paymentModeId)
        {
            var flat = await LockPayerAsync(conn, tx, request.FlatPublicId, societyId, category);

            var alreadySaved = await FindSavedPaymentAsync(conn, tx, request, societyId, flat?.id, key);
            if (alreadySaved != null)
                return alreadySaved;

            if (!request.AllowDuplicate)
                await CheckNotAddedBeforeAsync(conn, tx, request, societyId, flat?.id, category);

            var parts = category != Maintenance ? [new PaymentPart(request.Amount, request.Notes)]
                : HasOwnSplit(request) ? await UseRequestedSplitAsync(conn, tx, request, societyId, flat!.id)
                : await SplitOldestFirstAsync(conn, tx, request, societyId, flat!.id);

            var receiptId = Guid.NewGuid();
            var now = DateTime.UtcNow;

            foreach (var part in parts)
            {
                if (part.OldDues != null)
                    await _dapper.ExecuteAsync(conn, tx, SqlQueries.DeductAdjustmentRemainingAmount,
                        new { AdjustmentId = part.OldDues.id, Allocation = part.Amount, SocietyId = societyId });

                await _dapper.ExecuteAsync(conn, tx, SqlQueries.InsertMaintenancePayment, new
                {
                    SocietyId = societyId,
                    FlatId = flat?.id,
                    ReceiptId = receiptId,
                    BillId = part.Bill?.id,
                    AdjustmentId = part.OldDues?.id,
                    part.Amount,
                    request.PaymentDate,
                    PaymentModeId = paymentModeId,
                    request.ReferenceNumber,
                    request.ReceiptUrl,
                    part.Notes,
                    RecordedBy = userId,
                    IdempotencyKey = key,
                    Now = now,
                    Category = category
                });

                if (part.Bill != null)
                    await _dapper.ExecuteAsync(conn, tx, SqlQueries.RecalculateBillPayment, new { BillId = part.Bill.id, Now = now });
            }

            decimal? stillToPay = null;
            if (category == Maintenance)
            {
                stillToPay = await _dapper.QueryFirstOrDefaultAsync<decimal>(conn, tx, SqlQueries.FlatBalance,
                    new { SocietyId = societyId, FlatId = flat!.id });
                await _dapper.ExecuteAsync(conn, tx, SqlQueries.UpdateOutstandingAfterPayment,
                    new { SocietyId = societyId, ReceiptId = receiptId, OutstandingAfterPayment = stillToPay });
            }

            var bills = parts.Where(p => p.Bill != null)
                .Select(p => new MaintenancePaymentAllocation(p.Bill!.public_id, p.Amount, p.Bill.period))
                .ToList();
            var advance = category == Maintenance ? parts.Where(p => p.IsAdvance).Sum(p => p.Amount) : 0m;
            return SavedResponse(request, category, receiptId, bills, advance, stillToPay);
        }

        /// <summary>
        /// Locks the flat, or the society when other income has no flat, so payments are saved one at a time.
        /// </summary>
        private async Task<FlatRow?> LockPayerAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid? flatPublicId, long societyId, string category)
        {
            if (flatPublicId is null && category != Maintenance)
            {
                await _dapper.ExecuteAsync(conn, tx, "SELECT pg_advisory_xact_lock(@SocietyId)", new { SocietyId = societyId });
                return null;
            }

            return await _dapper.QueryFirstOrDefaultAsync<FlatRow>(conn, tx, SqlQueries.LockFlatByPublicId,
                new { FlatPublicId = flatPublicId, SocietyId = societyId })
                ?? throw new NotFoundException("flat");
        }

        /// <summary>Asks before saving what looks like the same payment again. The user can still save it with AllowDuplicate.</summary>
        private async Task CheckNotAddedBeforeAsync(
            NpgsqlConnection conn, NpgsqlTransaction tx, MaintenancePaymentRequest request, long societyId, long? flatId, string category)
        {
            if (category == Maintenance && await _dapper.QueryFirstOrDefaultAsync<bool>(conn, tx, SqlQueries.SamePaymentExists,
                    new { SocietyId = societyId, FlatId = flatId, request.Amount, Date = request.PaymentDate.Date }))
                throw new PossibleDuplicateException("The same amount is already added for this flat on this date.");

            if (!string.IsNullOrWhiteSpace(request.ReferenceNumber)
                && await _dapper.QueryFirstOrDefaultAsync<bool>(conn, tx, SqlQueries.ReferenceExists,
                    new { SocietyId = societyId, Reference = request.ReferenceNumber.Trim() }))
                throw new PossibleDuplicateException("This reference number is already used in another payment.");
        }

        private static bool HasOwnSplit(MaintenancePaymentRequest request)
            => request.Allocations != null || request.OpeningBalanceAllocations != null || request.AdvanceAmount.HasValue;

        /// <summary>The usual split: old dues first, then the oldest unpaid bills, and the rest is advance.</summary>
        private async Task<List<PaymentPart>> SplitOldestFirstAsync(
            NpgsqlConnection conn, NpgsqlTransaction tx, MaintenancePaymentRequest request, long societyId, long flatId)
        {
            var oldDues = await _dapper.QueryAsync<AdjustmentRow>(conn, tx, SqlQueries.LockOpeningBalanceAdjustments,
                new { FlatId = flatId, SocietyId = societyId, EntryType = EntryTypeCodes.OpeningBalance });
            var bills = await _dapper.QueryAsync<BillRow>(conn, tx, SqlQueries.LockUnpaidBillsByFlat,
                new { FlatId = flatId, SocietyId = societyId });

            var parts = new List<PaymentPart>();
            var left = request.Amount;

            foreach (var due in oldDues)
                Take(due.remaining_amount, amount => new PaymentPart(amount, OldDuesNote, OldDues: due));
            foreach (var bill in bills)
                Take(bill.amount - bill.paid_amount, amount => new PaymentPart(amount, request.Notes, Bill: bill));
            if (left > 0)
                parts.Add(new PaymentPart(left, AdvanceNote));

            return parts;

            void Take(decimal due, Func<decimal, PaymentPart> toPart)
            {
                var amount = Math.Min(due, left);
                if (amount <= 0) return;
                parts.Add(toPart(amount));
                left -= amount;
            }
        }

        /// <summary>The split chosen on the website. Refuses anything that would overpay a bill or old dues.</summary>
        private async Task<List<PaymentPart>> UseRequestedSplitAsync(
            NpgsqlConnection conn, NpgsqlTransaction tx, MaintenancePaymentRequest request, long societyId, long flatId)
        {
            var forBills = request.Allocations ?? [];
            var forOldDues = request.OpeningBalanceAllocations ?? [];
            var advance = request.AdvanceAmount ?? 0m;

            if (advance < 0 || forBills.Any(x => x.Amount <= 0) || forOldDues.Any(x => x.Amount <= 0))
                throw new ValidationException("Receipt and allocation amounts must be positive.");
            if (forBills.DistinctBy(x => x.BillPublicId).Count() != forBills.Count
                || forOldDues.DistinctBy(x => x.AdjustmentPublicId).Count() != forOldDues.Count)
                throw new ValidationException("A bill or old due may appear only once in a receipt.");
            if (forBills.Sum(x => x.Amount) + forOldDues.Sum(x => x.Amount) + advance != request.Amount)
                throw new ValidationException("Receipt amount must equal bill allocations plus opening-balance allocations plus advance.");

            var oldDues = (await _dapper.QueryAsync<AdjustmentRow>(conn, tx, SqlQueries.LockSelectedOpeningAdjustments, new
            {
                FlatId = flatId,
                SocietyId = societyId,
                EntryType = EntryTypeCodes.OpeningBalance,
                AdjustmentPublicIds = forOldDues.Select(x => x.AdjustmentPublicId).ToArray()
            })).ToDictionary(x => x.public_id);
            var bills = (await _dapper.QueryAsync<BillRow>(conn, tx, SqlQueries.LockSelectedBillsByPublicIds, new
            {
                FlatId = flatId,
                SocietyId = societyId,
                BillPublicIds = forBills.Select(x => x.BillPublicId).ToArray()
            })).ToDictionary(x => x.public_id);

            var parts = new List<PaymentPart>();
            foreach (var item in forOldDues)
            {
                if (!oldDues.TryGetValue(item.AdjustmentPublicId, out var due))
                    throw new ValidationException("One or more opening-balance adjustments are invalid or do not belong to this flat.");
                if (item.Amount > due.remaining_amount)
                    throw new ValidationException("Opening-balance allocation exceeds the remaining adjustment.");
                parts.Add(new PaymentPart(item.Amount, OldDuesNote, OldDues: due));
            }
            foreach (var item in forBills)
            {
                if (!bills.TryGetValue(item.BillPublicId, out var bill))
                    throw new ValidationException("One or more bills are invalid, deleted, or do not belong to this flat.");
                if (item.Amount > bill.amount - bill.paid_amount)
                    throw new ValidationException($"Allocation exceeds the remaining balance for bill {bill.period}.");
                parts.Add(new PaymentPart(item.Amount, request.Notes, Bill: bill));
            }
            if (advance > 0)
                parts.Add(new PaymentPart(advance, AdvanceNote));

            return parts;
        }

        /// <summary>Returns the payment saved earlier with the same key, or null if this is a new one.</summary>
        private async Task<MaintenancePaymentResponse?> FindSavedPaymentAsync(
            NpgsqlConnection conn, NpgsqlTransaction tx, MaintenancePaymentRequest request, long societyId, long? flatId, string key)
        {
            var rows = (await _dapper.QueryAsync<SavedRow>(conn, tx, SqlQueries.GetAllocationsByIdempotencyKey,
                new { SocietyId = societyId, IdempotencyKey = key })).ToList();
            if (rows.Count == 0)
                return null;
            if (rows.Any(r => r.flat_id != flatId))
                throw new ConflictException("The idempotency key is already associated with another flat.");
            if (rows.All(r => r.is_deleted))
                throw new ConflictException("The idempotency key belongs to a reversed receipt and cannot be reused.");

            var bills = rows.Where(r => r.bill_public_id != null)
                .Select(r => new MaintenancePaymentAllocation(r.bill_public_id!.Value, r.allocated_amount, r.period))
                .ToList();
            var category = rows[0].category;
            var advance = category == Maintenance
                ? rows.Where(r => r.bill_public_id == null && r.adjustment_public_id == null).Sum(r => r.allocated_amount)
                : 0m;
            return SavedResponse(request, category, rows[0].receipt_id, bills, advance, rows[0].outstanding_after_payment);
        }

        private static MaintenancePaymentResponse SavedResponse(MaintenancePaymentRequest request, string category, Guid receiptId,
            List<MaintenancePaymentAllocation> bills, decimal advance, decimal? stillToPay) => new()
        {
            ReceiptId = receiptId,
            FlatPublicId = request.FlatPublicId,
            Category = category,
            Amount = request.Amount,
            CashReceived = request.Amount,
            PaymentDate = request.PaymentDate,
            ReferenceNumber = request.ReferenceNumber,
            Notes = request.Notes,
            TotalPaid = bills.Sum(b => b.AllocatedAmount),
            Allocations = bills,
            RemainingAdvance = advance,
            OutstandingAfterPayment = stillToPay,
            Message = advance > 0 && bills.Count == 0
                ? $"No outstanding bills found. \u20b9{advance:N2} has been recorded as advance credit."
                : null
        };

        private async Task<short> GetPaymentModeIdAsync(string code)
        {
            var id = await _db.payment_modes.Where(m => m.code == code).Select(m => m.id).FirstOrDefaultAsync();
            return id != 0 ? id : throw new ValidationException($"Invalid payment mode code: {code}");
        }

        // ------------------------------------------------------------------ //
        //  Reading, editing and removing payments                              //
        // ------------------------------------------------------------------ //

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
        /// Retrieves all maintenance payments for a specific flat.
        /// </summary>
        public async Task<IEnumerable<MaintenancePaymentResponse>> GetMaintenancePaymentsByFlatAsync(Guid flatPublicId, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var payments = await _maintenancePaymentRepo.GetByFlatPublicIdAsync(flatPublicId, societyId);
            return payments.Select(MapToResponse);
        }

        /// <summary>One month for every flat: billed, paid and still to pay.</summary>
        public async Task<MaintenanceMonthResponse> GetMonthAsync(long userId, string? period)
        {
            var currentPeriod = BillingPeriodPolicy.GetCurrentPeriod();
            period = string.IsNullOrWhiteSpace(period) ? currentPeriod : period;
            if (!BillingPeriodPolicy.IsValid(period))
                throw new ValidationException("Period format must be yyyy-MM (e.g., 2026-02)");

            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var society = await _db.societies.AsNoTracking()
                .Where(s => s.id == societyId)
                .Select(s => new { s.name, s.onboarding_date })
                .FirstAsync();

            var flats = (await _dapper.QueryAsync<MaintenanceMonthFlat>(SqlQueries.MonthByFlat,
                new { SocietyId = societyId, Period = period })).ToList();

            var month = DateTime.ParseExact(period, "yyyy-MM", CultureInfo.InvariantCulture);
            var firstPeriod = society.onboarding_date.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            return new MaintenanceMonthResponse(
                society.name,
                period,
                string.CompareOrdinal(period, firstPeriod) > 0 ? month.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture) : null,
                string.CompareOrdinal(period, currentPeriod) < 0 ? month.AddMonths(1).ToString("yyyy-MM", CultureInfo.InvariantCulture) : null,
                flats.Sum(f => f.Billed),
                flats.Sum(f => f.Paid),
                flats);
        }

        /// <summary>One receipt with all its parts added up. Accepts the receipt id or the id of any part.</summary>
        public async Task<ReceiptResponse> GetReceiptAsync(Guid id, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var receiptId = (await FindActivePaymentAsync(id, societyId)).receipt_id;

            var parts = await _db.maintenance_payments.AsNoTracking()
                .Include(p => p.society).Include(p => p.flat).Include(p => p.bill)
                .Include(p => p.payment_mode).Include(p => p.recorded_byNavigation)
                .Where(p => p.society_id == societyId && p.receipt_id == receiptId && !p.is_deleted)
                .OrderBy(p => p.id)
                .ToListAsync();

            var first = parts[0];
            return new ReceiptResponse
            {
                ReceiptId = receiptId,
                Category = first.category,
                SocietyName = first.society?.name,
                FlatPublicId = first.flat?.public_id,
                FlatNo = first.flat?.flat_no,
                OwnerName = first.flat?.owner_name,
                ContactMobile = first.flat?.contact_mobile,
                TenantName = first.flat?.tenant_name,
                TenantMobile = first.flat?.tenant_mobile,
                PaymentDate = first.payment_date,
                PaymentModeCode = first.payment_mode?.code,
                PaymentModeName = first.payment_mode?.display_name,
                ReferenceNumber = first.reference_number,
                RecordedByName = first.recorded_byNavigation?.name,
                Amount = parts.Sum(p => p.amount),
                OldDues = parts.Where(p => p.adjustment_id != null).Sum(p => p.amount),
                Bills = parts.Where(p => p.bill != null)
                    .GroupBy(p => p.bill!.period)
                    .OrderBy(g => g.Key)
                    .Select(g => new ReceiptBill(g.Key, g.Sum(p => p.amount)))
                    .ToList(),
                Advance = first.category == Maintenance
                    ? parts.Where(p => p.bill_id == null && p.adjustment_id == null).Sum(p => p.amount)
                    : 0m,
                StillToPay = first.outstanding_after_payment
            };
        }

        /// <summary>
        /// Corrects the details of a payment. The amount can't be edited: undo the payment and add it again.
        /// Date, method, reference and link belong to the receipt, so they change on all its parts.
        /// </summary>
        public async Task<MaintenancePaymentResponse> UpdateMaintenancePaymentAsync(Guid publicId, long userId, UpdateMaintenancePaymentRequest request)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var payment = await FindActivePaymentAsync(publicId, societyId);

            if (request.Amount.HasValue && request.Amount.Value != payment.amount)
                throw new ConflictException("Allocated receipt amounts cannot be edited. Reverse the whole receipt and re-record it instead.");
            if (request.PaymentDate.HasValue)
                await CheckNotBeforeOnboardingAsync(societyId, request.PaymentDate.Value);
            short? modeId = request.PaymentModeCode != null ? await GetPaymentModeIdAsync(request.PaymentModeCode) : null;

            var parts = await _db.maintenance_payments
                .Where(p => p.society_id == societyId && p.receipt_id == payment.receipt_id && !p.is_deleted)
                .ToListAsync();
            foreach (var part in parts)
            {
                part.payment_date = request.PaymentDate ?? part.payment_date;
                part.payment_mode_id = modeId ?? part.payment_mode_id;
                part.reference_number = request.ReferenceNumber ?? part.reference_number;
                part.receipt_url = request.ReceiptUrl ?? part.receipt_url;
            }
            if (request.Notes != null) payment.notes = request.Notes;

            await _db.SaveChangesAsync();
            return await GetMaintenancePaymentAsync(payment.public_id, userId);
        }

        /// <summary>
        /// Removes a whole receipt, so the flat owes that money again. Accepts the receipt id
        /// (given when a payment is saved) or the id of any of its parts.
        /// </summary>
        public async Task DeleteMaintenancePaymentAsync(Guid id, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var payment = await FindActivePaymentAsync(id, societyId);

            var (conn, tx) = await _dapper.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using (conn)
            await using (tx)
            {
                await RemoveReceiptAsync(conn, tx, payment.receipt_id, payment.flat_id, societyId, userId);
                await tx.CommitAsync();
            }
        }

        /// <summary>Removes many receipts together. Those that are already removed stay as they are.</summary>
        public async Task UndoManyAsync(UndoManyPaymentsRequest request, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var receipts = await _db.maintenance_payments.AsNoTracking()
                .Where(p => p.society_id == societyId && request.ReceiptIds.Contains(p.receipt_id) && !p.is_deleted)
                .Select(p => new { p.receipt_id, p.flat_id })
                .Distinct().OrderBy(p => p.flat_id)
                .ToListAsync();

            var (conn, tx) = await _dapper.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await using (conn)
            await using (tx)
            {
                foreach (var receipt in receipts)
                    await RemoveReceiptAsync(conn, tx, receipt.receipt_id, receipt.flat_id, societyId, userId);
                await tx.CommitAsync();
            }
        }

        /// <summary>Removes one receipt inside the caller's transaction.</summary>
        private async Task RemoveReceiptAsync(
            NpgsqlConnection conn, NpgsqlTransaction tx, Guid receiptId, long? flatId, long societyId, long userId)
        {
            // Same flat lock as payments, so an undo and a new payment never mix.
            await _dapper.QueryFirstOrDefaultAsync<long>(conn, tx, SqlQueries.LockFlatById,
                new { FlatId = flatId, SocietyId = societyId });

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
        }

        /// <summary>Finds a payment that is not removed, by its own id or its receipt id.</summary>
        private async Task<maintenance_payment> FindActivePaymentAsync(Guid id, long societyId)
            => await _db.maintenance_payments
                .Where(p => (p.public_id == id || p.receipt_id == id) && p.society_id == societyId && !p.is_deleted)
                .OrderBy(p => p.id)
                .FirstOrDefaultAsync()
               ?? throw new NotFoundException("Maintenance payment", id.ToString());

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
            PaymentModeCode = p.PaymentModeCode,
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

        /// <summary>Refuses a date from before the society started using FlatLedger.</summary>
        private async Task CheckNotBeforeOnboardingAsync(long societyId, DateTime paymentDate)
        {
            var onboardingDate = await _db.societies
                .Where(s => s.id == societyId && !s.is_deleted)
                .Select(s => (DateOnly?)s.onboarding_date)
                .FirstOrDefaultAsync()
                ?? throw new NotFoundException("Society", societyId.ToString());

            var date = DateOnly.FromDateTime(paymentDate);
            SocietyAccounts.CheckDate(date, onboardingDate);
        }

        // ── Dapper-only projection types (not tracked by EF Core) ──────────

        /// <summary>One part of a payment: for old dues, for a bill, or (when neither) advance or other income.</summary>
        private sealed record PaymentPart(decimal Amount, string? Notes, BillRow? Bill = null, AdjustmentRow? OldDues = null)
        {
            public bool IsAdvance => Bill == null && OldDues == null;
        }

        private sealed class SavedRow
        {
            public Guid receipt_id { get; init; }
            public long? flat_id { get; init; }
            public string category { get; init; } = Maintenance;
            public bool is_deleted { get; init; }
            public Guid? bill_public_id { get; init; }
            public Guid? adjustment_public_id { get; init; }
            public string? period { get; init; }
            public decimal allocated_amount { get; init; }
            public decimal? outstanding_after_payment { get; init; }
        }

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
