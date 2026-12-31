using SocietyLedger.Application.DTOs.Billing;
using SocietyLedger.Application.DTOs.Flat;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Domain.Entities;
using SocietyLedger.Domain.Exceptions;
using Microsoft.Extensions.Logging;
using SocietyLedger.Infrastructure.Persistence.Contexts;
using SocietyLedger.Infrastructure.Services.Common;
using Microsoft.EntityFrameworkCore;

namespace SocietyLedger.Infrastructure.Services
{
    public class FlatService : IFlatService
    {
        private readonly IFlatRepository _repo;
        private readonly IUserContext _userContext;
        private readonly AppDbContext _db;
        private readonly ILogger<FlatService> _logger;
        private readonly IBillRepository? _billRepo;
        private readonly IMaintenanceConfigRepository? _maintConfigRepo;
        private readonly IBillingService? _billingService;
        private readonly IAdjustmentRepository? _adjustmentRepo;
        private readonly IMaintenancePaymentRepository? _mpRepo;

        public FlatService(
            IFlatRepository repo,
            IUserContext userContext,
            AppDbContext db,
            ILogger<FlatService> logger)
        {
            _repo = repo;
            _userContext = userContext;
            _db = db;
            _logger = logger;
        }

        public FlatService(
            IFlatRepository repo,
            IBillRepository billRepo,
            IUserContext userContext,
            AppDbContext db,
            ILogger<FlatService> logger,
            IMaintenanceConfigRepository maintConfigRepo,
            IBillingService billingService,
            IAdjustmentRepository adjustmentRepo,
            IMaintenancePaymentRepository mpRepo)
        {
            _repo = repo;
            _userContext = userContext;
            _db = db;
            _logger = logger;
            _billRepo = billRepo;
            _maintConfigRepo = maintConfigRepo;
            _billingService = billingService;
            _adjustmentRepo = adjustmentRepo;
            _mpRepo = mpRepo;
        }

        /// <summary>
        /// Returns all flats for a society.
        /// </summary>
        public async Task<IEnumerable<FlatResponseDto>> GetBySocietyIdAsync(long societyId)
        {
            var list = await _repo.GetBySocietyIdAsync(societyId);
            return list.Select(f => MapToDto(f));
        }
        /// <summary>
        /// Create a new flat and return the created DTO.
        /// </summary>
        public async Task<FlatResponseDto> CreateAsync(CreateFlatDto dto, long userId)
        {
            if (dto == null) throw new ArgumentNullException(nameof(dto));

            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var flatNo = dto.FlatNo.Trim();
            var oldDues = dto.OldDues ?? 0m;
            if (oldDues != 0 && !await _db.HasOpeningBalanceAsync(societyId))
                throw new ConflictException("Enter this flat's old dues in the opening balance.");

            // Check for duplicate flat number in the society
            var existingFlat = await _repo.GetByFlatNoAndSocietyAsync(flatNo, societyId);
            if (existingFlat != null)
                throw new DuplicateException("flat", "flat number");

            // Get status by code if provided, otherwise use default
            short? statusId = null;
            if (!string.IsNullOrEmpty(dto.StatusCode))
            {
                var status = await _repo.GetByCodeAsync(dto.StatusCode);
                if (status == null)
                    throw new ValidationException($"Invalid flat status code: {dto.StatusCode}");
                statusId = status.Id;
            }

            var now = DateTime.UtcNow;

            var domain = new Flat
            {
                PublicId = Guid.NewGuid(),
                SocietyId = societyId,
                FlatNo = flatNo,
                OwnerName = Clean(dto.OwnerName),
                ContactMobile = MobileNumber.Clean(dto.ContactMobile),
                ContactEmail = Clean(dto.ContactEmail),
                TenantName = Clean(dto.TenantName),
                TenantMobile = MobileNumber.Clean(dto.TenantMobile),
                TenantEmail = Clean(dto.TenantEmail),
                MaintenanceAmount = dto.MaintenanceAmount ?? 0m,
                StatusId = statusId,
                CreatedAt = now,
                UpdatedAt = now
            };

            if (oldDues == 0)
            {
                await _repo.AddAsync(domain);
                await _repo.SaveChangesAsync();
            }
            else
            {
                await using var tx = await _db.Database.BeginTransactionAsync();
                await _repo.AddAsync(domain);
                await _repo.SaveChangesAsync();
                await AddOldDuesAsync(domain.PublicId, societyId, oldDues, userId);
                await tx.CommitAsync();
            }

            _logger.LogInformation("Flat created successfully for FlatNo {FlatNo}", dto.FlatNo);
            return MapToDto(domain);
        }


        private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>Old dues of a flat added after the opening balance. Less than 0 is advance.</summary>
        private async Task AddOldDuesAsync(Guid flatPublicId, long societyId, decimal amount, long userId)
        {
            var flatId = await _db.flats.Where(f => f.public_id == flatPublicId).Select(f => f.id).SingleAsync();
            _db.adjustments.Add(new Persistence.Entities.adjustment
            {
                society_id = societyId,
                flat_id = flatId,
                amount = amount,
                remaining_amount = amount,
                reason = "Old dues when the flat was added",
                created_by = userId,
                entry_type = EntryTypeCodes.OpeningBalance,
                created_at = DateTime.UtcNow
            });
            await _db.SaveChangesAsync();
        }

        /// <summary>
        /// Get a flat by its public UUID with tenant isolation.
        /// </summary>
        public async Task<FlatResponseDto?> GetByPublicIdAsync(Guid publicId, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);

            var domain = await _repo.GetByPublicIdAsync(publicId, societyId);
            if (domain == null)
                throw new NotFoundException("Flat", publicId.ToString());
            return MapToDto(domain);
        }

        /// <summary>
        /// Update an existing flat with tenant isolation. Returns the updated DTO if found, or null if not.
        /// </summary>
        public async Task<FlatResponseDto?> UpdateAsync(UpdateFlatDto dto, long userId)
        {
            if (dto == null) throw new ArgumentNullException(nameof(dto));

            var societyId = await _userContext.GetSocietyIdAsync(userId);

            var existing = await _repo.GetByPublicIdAsync(dto.PublicId, societyId);
            if (existing == null)
                throw new NotFoundException("Flat", dto.PublicId.ToString());

            // Check for duplicate flat number if changing
            var flatNo = dto.FlatNo?.Trim() ?? existing.FlatNo;
            if (flatNo != existing.FlatNo)
            {
                var conflictingFlat = await _repo.GetByFlatNoAndSocietyAsync(flatNo, existing.SocietyId);
                if (conflictingFlat != null && conflictingFlat.PublicId != existing.PublicId)
                    throw new DuplicateException("flat", "flat number");
            }

            // Get status by code if provided
            short? statusId = existing.StatusId;
            if (dto.StatusCode != null)
            {
                var status = await _repo.GetByCodeAsync(dto.StatusCode);
                if (status == null)
                    throw new ValidationException($"Invalid flat status code: {dto.StatusCode}");
                statusId = status.Id;

                // A flat that still owes money cannot be marked vacant.
                if (status.Code == FlatStatusCodes.Vacant && statusId != existing.StatusId)
                {
                    var (_, _, balance) = await GetFlatDuesAsync(existing.Id);
                    if (balance > 0)
                        throw new ConflictException(
                            $"Cannot mark flat '{existing.FlatNo}' as vacant — it still owes \u20b9{balance:N2}. Add that payment first.");
                }
            }

            // A field left out stays as it is; an empty one is cleared.
            existing.FlatNo = flatNo;
            existing.OwnerName = dto.OwnerName is null ? existing.OwnerName : Clean(dto.OwnerName);
            existing.ContactMobile = dto.ContactMobile is null ? existing.ContactMobile : MobileNumber.Clean(dto.ContactMobile);
            existing.ContactEmail = dto.ContactEmail is null ? existing.ContactEmail : Clean(dto.ContactEmail);
            existing.TenantName = dto.TenantName is null ? existing.TenantName : Clean(dto.TenantName);
            existing.TenantMobile = dto.TenantMobile is null ? existing.TenantMobile : MobileNumber.Clean(dto.TenantMobile);
            existing.TenantEmail = dto.TenantEmail is null ? existing.TenantEmail : Clean(dto.TenantEmail);
            existing.MaintenanceAmount = dto.MaintenanceAmount ?? existing.MaintenanceAmount;
            existing.StatusId = statusId;
            existing.UpdatedAt = DateTime.UtcNow;

            await _repo.UpdateAsync(existing, societyId);
            await _repo.SaveChangesAsync();

            _logger.LogInformation("Flat updated successfully for PublicId {PublicId}", dto.PublicId);
            return MapToDto(existing);
        }


        /// <summary>
        /// Delete a flat by its public UUID with tenant isolation. Returns true if deleted, false if not found.
        /// </summary>
        public async Task<bool> DeleteByPublicIdAsync(Guid publicId, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);

            var existing = await _repo.GetByPublicIdAsync(publicId, societyId);
            if (existing == null)
                throw new NotFoundException("Flat", publicId.ToString());

            // A flat that owes money, or has paid ahead, must be settled first.
            var (_, _, balance) = await GetFlatDuesAsync(existing.Id);
            if (balance != 0)
                throw new ConflictException(balance > 0
                    ? $"Cannot delete flat '{existing.FlatNo}' — it still owes \u20b9{balance:N2}. Settle all dues before deleting."
                    : $"Cannot delete flat '{existing.FlatNo}' — it has paid \u20b9{-balance:N2} in advance. Return the advance before deleting.");

            await _repo.DeleteByPublicIdAsync(publicId, societyId);
            await _repo.SaveChangesAsync();
            _logger.LogInformation("Flat deleted successfully for PublicId {PublicId}", publicId);
            return true;
        }


        public async Task<IEnumerable<FlatStatusDto>> GetAllAsync()
        {
            var statuses = await _repo.GetAllAsync();
            return statuses.Select(s => new FlatStatusDto(s.Code, s.DisplayName));
        }

        /// <summary>
        /// Returns the ledger for a flat, including all adjustments and payments, with running balance.
        /// </summary>
        public async Task<FlatLedgerResponse> GetFlatLedgerAsync(Guid publicId, long userId, DateTime? startDate = null, DateTime? endDate = null)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var startDateUtc = startDate.HasValue
                ? DateTime.SpecifyKind(startDate.Value, DateTimeKind.Utc)
                : (DateTime?)null;
            var endDateUtc = endDate.HasValue
                ? DateTime.SpecifyKind(endDate.Value, DateTimeKind.Utc)
                : (DateTime?)null;

            // Get flat by publicId and verify it belongs to user's society
            var flat = await _db.flats.AsNoTracking().FirstOrDefaultAsync(f => f.public_id == publicId && f.society_id == societyId);
            if (flat == null)
                throw new NotFoundException("Flat", publicId.ToString());

            var flatId = flat.id;
            var ledgerEntries = new List<FlatLedgerEntryDto>();

            // Opening-balance adjustments are ledger entries. Monthly maintenance
            // charges come from bills; including legacy monthly adjustments here
            // would double-count charges after bill generation.
            var adjustmentsQuery = _db.adjustments.AsNoTracking()
                .Where(a => a.flat_id == flatId
                         && a.entry_type == EntryTypeCodes.OpeningBalance
                         && !a.is_deleted);

            var paymentsQuery = _db.maintenance_payments.AsNoTracking()
                .Where(p => p.flat_id == flatId && !p.is_deleted && p.reversed_at == null
                         && p.category == "maintenance"); // parking and other income is not towards dues

            if (startDateUtc.HasValue)
                adjustmentsQuery = adjustmentsQuery.Where(a => a.created_at >= startDateUtc.Value);
            if (endDateUtc.HasValue)
                adjustmentsQuery = adjustmentsQuery.Where(a => a.created_at <= endDateUtc.Value);

            if (startDateUtc.HasValue)
                paymentsQuery = paymentsQuery.Where(p => p.payment_date >= startDateUtc.Value);
            if (endDateUtc.HasValue)
                paymentsQuery = paymentsQuery.Where(p => p.payment_date <= endDateUtc.Value);

            var adjustments = await adjustmentsQuery
                .OrderBy(a => a.created_at)
                .ToListAsync();
            var openingBalances = adjustments
                .Where(a => a.remaining_amount > 0)
                .Select(a => new FlatLedgerOpeningBalanceDto
                {
                    AdjustmentPublicId = a.public_id,
                    Description = a.reason,
                    RemainingAmount = a.remaining_amount
                })
                .ToList();

            // Get all payments for the flat
            var payments = await paymentsQuery
                .OrderBy(p => p.payment_date)
                .ToListAsync();

            // Calculate opening balance (sum of adjustments before startDate minus payments before startDate)
            decimal openingBalance = 0;
            if (startDateUtc.HasValue)
            {
                var adjustmentsBefore = await _db.adjustments.AsNoTracking()
                    .Where(a => a.flat_id == flatId && a.created_at < startDateUtc.Value && !a.is_deleted)
                    .SumAsync(a => (decimal?)a.amount) ?? 0;

                var paymentsBefore = await _db.maintenance_payments.AsNoTracking()
                    .Where(p => p.flat_id == flatId && p.payment_date < startDateUtc.Value && !p.is_deleted && p.reversed_at == null
                             && p.category == "maintenance")
                    .SumAsync(p => (decimal?)p.amount) ?? 0;

                var billsBefore = await _db.bills.AsNoTracking()
                    .Where(b => b.flat_id == flatId
                             && b.generated_at < startDateUtc.Value
                             && !b.is_deleted
                             && b.status_code != BillStatusCodes.Cancelled)
                    .SumAsync(b => (decimal?)b.amount) ?? 0;

                openingBalance = adjustmentsBefore + billsBefore - paymentsBefore;
            }

            // Add adjustment entries
            foreach (var adj in adjustments)
            {
                // Extract period from reason if it's monthly maintenance
                string? period = null;
                if (adj.entry_type == EntryTypeCodes.MonthlyMaintenance && adj.reason != null && adj.reason.Contains(" - "))
                {
                    var parts = adj.reason.Split(" - ");
                    if (parts.Length > 1)
                        period = parts[1];
                }

                ledgerEntries.Add(new FlatLedgerEntryDto
                {
                    Date = adj.created_at,
                    EntryType = "maintenance",
                    Period = period,
                    Charge = adj.amount,
                    Payment = 0,
                    Balance = 0, // Will be calculated below
                    Description = adj.reason,
                    ReferenceNumber = null
                });
            }

            var billsQuery = _db.bills.AsNoTracking()
                .Where(b => b.flat_id == flatId
                         && !b.is_deleted
                         && b.status_code != BillStatusCodes.Cancelled);
            if (startDateUtc.HasValue)
                billsQuery = billsQuery.Where(b => b.generated_at >= startDateUtc.Value);
            if (endDateUtc.HasValue)
                billsQuery = billsQuery.Where(b => b.generated_at <= endDateUtc.Value);

            var bills = await billsQuery.OrderBy(b => b.generated_at).ToListAsync();
            var billIds = bills.Select(b => b.id).ToArray();
            var activeAllocations = billIds.Length == 0
                ? new Dictionary<long, decimal>()
                : await _db.maintenance_payments
                    .Where(p => p.bill_id.HasValue
                             && billIds.Contains(p.bill_id.Value)
                             && !p.is_deleted
                             && p.reversed_at == null
                             && p.adjustment_id == null)
                    .GroupBy(p => p.bill_id!.Value)
                    .Select(g => new { BillId = g.Key, Amount = g.Sum(p => p.amount) })
                    .ToDictionaryAsync(x => x.BillId, x => x.Amount);

            var ledgerBills = bills.Select(b =>
            {
                var paid = activeAllocations.GetValueOrDefault(b.id);
                return new FlatLedgerBillDto
                {
                    BillPublicId = b.public_id,
                    Period = b.period,
                    Amount = b.amount,
                    PaidAmount = paid,
                    BalanceAmount = Math.Max(b.amount - paid, 0m),
                    StatusCode = b.status_code
                };
            }).ToList();
            foreach (var bill in bills)
            {
                ledgerEntries.Add(new FlatLedgerEntryDto
                {
                    Date = bill.generated_at,
                    EntryType = "maintenance",
                    Period = bill.period,
                    Charge = bill.amount,
                    Payment = 0,
                    Balance = 0,
                    Description = $"Maintenance bill - {bill.period}",
                    ReferenceNumber = null,
                    BillPublicId = bill.public_id
                });
            }

            // Add payment entries
            foreach (var pmt in payments)
            {
                ledgerEntries.Add(new FlatLedgerEntryDto
                {
                    Date = pmt.payment_date,
                    EntryType = "payment",
                    Period = null, // Payments are not linked to specific period
                    Charge = 0,
                    Payment = pmt.amount,
                    Balance = 0, // Will be calculated below
                    Description = $"Payment - {pmt.notes ?? ""}",
                    ReferenceNumber = pmt.reference_number
                });
            }

            // Sort all entries by date and calculate running balance
            ledgerEntries = ledgerEntries.OrderBy(e => e.Date).ToList();
            decimal runningBalance = openingBalance;

            foreach (var entry in ledgerEntries)
            {
                runningBalance += entry.Charge - entry.Payment;
                entry.Balance = runningBalance;
            }

            var dues = await GetFlatDuesAsync(flatId);

            _logger.LogInformation("Flat ledger retrieved for flat {PublicId}", publicId);

            return new FlatLedgerResponse
            {
                FlatPublicId = flat.public_id,
                FlatNo = flat.flat_no,
                OwnerName = flat.owner_name,
                OpeningBalance = openingBalance,
                ClosingBalance = runningBalance,
                Entries = ledgerEntries,
                Bills = ledgerBills,
                OpeningBalances = openingBalances,
                TotalOutstanding = Math.Max(dues.Balance, 0m),
                TotalAdvance = Math.Max(-dues.Balance, 0m)
            };
        }

        /// <summary>
        /// What a flat owes: old dues + unpaid bills − unused advance (same rule as SqlQueries.MemberDues).
        /// A negative balance means the flat is in credit.
        /// </summary>
        private async Task<(decimal Opening, decimal Bills, decimal Balance)> GetFlatDuesAsync(long flatId)
        {
            var opening = await _db.adjustments
                .Where(a => a.flat_id == flatId && a.entry_type == EntryTypeCodes.OpeningBalance && !a.is_deleted)
                .SumAsync(a => (decimal?)a.remaining_amount) ?? 0m;

            var billed = await _db.bills
                .Where(b => b.flat_id == flatId && !b.is_deleted && b.status_code != BillStatusCodes.Cancelled)
                .SumAsync(b => (decimal?)b.amount) ?? 0m;

            var payments = await _db.maintenance_payments
                .Where(p => p.flat_id == flatId && !p.is_deleted && p.reversed_at == null
                         && p.category == "maintenance" && p.adjustment_id == null)
                .Select(p => new { p.amount, IsAdvance = p.bill_id == null })
                .ToListAsync();

            var bills = billed - payments.Where(p => !p.IsAdvance).Sum(p => p.amount);
            var advance = payments.Where(p => p.IsAdvance).Sum(p => p.amount);
            return (opening, bills, opening + bills - advance);
        }

        /// <summary>
        /// Returns the financial summary for a flat, including opening balance, bill outstanding, total charges, and payments.
        /// </summary>
        public async Task<FlatFinancialSummaryResponse> GetFlatFinancialSummaryAsync(Guid publicId, long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);

            var flat = await _db.flats.AsNoTracking()
                .FirstOrDefaultAsync(f => f.public_id == publicId
                                       && f.society_id == societyId
                                       && !f.is_deleted);

            if (flat == null)
                throw new NotFoundException("Flat", publicId.ToString());

            var dues = await GetFlatDuesAsync(flat.id);

            // Total Charges (optional for UI)
            var totalCharges = await _db.bills
                .Where(b => b.flat_id == flat.id && !b.is_deleted && b.status_code != BillStatusCodes.Cancelled)
                .SumAsync(b => (decimal?)b.amount) ?? 0;

            // Total Payments (for display only)
            var totalPayments = await _db.maintenance_payments
                .Where(p => p.flat_id == flat.id && !p.is_deleted && p.reversed_at == null)
                .GroupBy(p => p.receipt_id)
                .Select(g => (decimal?)g.Sum(p => p.amount))
                .SumAsync() ?? 0;

            _logger.LogInformation("Financial summary retrieved for flat {PublicId}", publicId);

            return new FlatFinancialSummaryResponse
            {
                OpeningBalanceRemaining = dues.Opening,
                BillOutstanding = dues.Bills,
                TotalOutstanding = dues.Balance,
                TotalCharges = totalCharges,
                TotalPayments = totalPayments
            };
        }


        /// <summary>
        /// Returns all flats for the logged-in user's society.
        /// </summary>
        public async Task<IEnumerable<FlatResponseDto>> GetBySocietyAsync(long userId)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var list = await _repo.GetBySocietyIdAsync(societyId);
            return list.Select(MapToDto);
        }

        /// <summary>
        /// Create flats in bulk and optionally generate bills for the first month.
        /// </summary>
        public async Task<BulkCreateFlatsResponse> BulkCreateAsync(BulkCreateFlatsRequest request, long userId, bool skipBilling = false)
        {
            ArgumentNullException.ThrowIfNull(request);
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var succeeded = new List<FlatResponseDto>();
            var failed = new List<BulkFlatFailure>();

            for (var i = 0; i < request.Flats.Count; i++)
            {
                var item = request.Flats[i];
                try
                {
                    var duplicate = await _repo.GetByFlatNoAndSocietyAsync(item.FlatNo.Trim().ToUpperInvariant(), societyId);
                    if (duplicate != null)
                        throw new DuplicateException("flat", "flat number");

                    var create = new CreateFlatDto(item.FlatNo, item.OwnerName, item.ContactMobile,
                        item.ContactEmail,
                        item.TenantName, item.TenantMobile, item.TenantEmail, null, item.StatusCode);
                    succeeded.Add(await CreateAsync(create, userId));
                }
                catch (Exception ex)
                {
                    failed.Add(new BulkFlatFailure(i, item.FlatNo, ex.Message));
                }
            }

            if (!skipBilling && succeeded.Count > 0 && _billingService != null)
            {
                var period = BillingPeriodPolicy.GetCurrentPeriod();
                await _billingService.GenerateBillsAsync(userId, period);
            }

            return new BulkCreateFlatsResponse(succeeded, failed);
        }

        /// <summary>
        /// Get financial summaries for multiple flats in bulk.
        /// </summary>
        public async Task<BulkFinancialSummaryResponse> GetBulkFinancialSummaryAsync(IEnumerable<Guid> flatPublicIds, long userId)
        {
            ArgumentNullException.ThrowIfNull(flatPublicIds);
            var summaries = new Dictionary<string, FlatFinancialSummaryResponse>();
            foreach (var flatId in flatPublicIds.Distinct())
            {
                try
                {
                    var summary = await GetFlatFinancialSummaryAsync(flatId, userId);
                    summaries[flatId.ToString()] = summary;
                }
                catch (NotFoundException)
                {
                    // Unknown or cross-society flats are intentionally skipped.
                }
            }
            return new BulkFinancialSummaryResponse { Summaries = summaries };
        }

        /// <summary>
        /// Get a paged list of flats for the logged-in user's society, with optional search and filtering.
        /// </summary>
        public async Task<PagedFlatsResponse> GetPagedAsync(
            long userId, string? search, string? statusCode, int page, int size,
            string sortBy, string sortDir)
        {
            var societyId = await _userContext.GetSocietyIdAsync(userId);
            var flats = (await _repo.GetBySocietyIdAsync(societyId)).ToList();

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim();
                flats = flats.Where(f =>
                    f.FlatNo.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    (f.OwnerName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (f.ContactEmail?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (f.ContactMobile?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
            }

            if (!string.IsNullOrWhiteSpace(statusCode))
                flats = flats.Where(f => string.Equals(f.StatusName, statusCode, StringComparison.OrdinalIgnoreCase)).ToList();

            var descending = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
            flats = sortBy?.ToLowerInvariant() switch
            {
                "owner" or "ownername" => descending
                    ? flats.OrderByDescending(f => f.OwnerName).ToList()
                    : flats.OrderBy(f => f.OwnerName).ToList(),
                "status" => descending
                    ? flats.OrderByDescending(f => f.StatusName).ToList()
                    : flats.OrderBy(f => f.StatusName).ToList(),
                _ => descending
                    ? flats.OrderByDescending(f => f.FlatNo).ToList()
                    : flats.OrderBy(f => f.FlatNo).ToList()
            };

            page = Math.Max(page, 1);
            size = Math.Max(size, 1);
            var total = flats.Count;
            var content = flats.Skip((page - 1) * size).Take(size).Select(MapToDto).ToList();

            return new PagedFlatsResponse
            {
                Content = content,
                TotalElements = total,
                TotalPages = (int)Math.Ceiling(total / (double)size),
                Page = page,
                Size = size
            };
        }

        #region Mapping helpers

        private static FlatResponseDto MapToDto(Flat f)
        {
            return new FlatResponseDto(
                f.PublicId,
                f.SocietyPublicId,
                f.FlatNo,
                f.OwnerName,
                f.ContactMobile,
                f.ContactEmail,
                f.TenantName,
                f.TenantMobile,
                f.TenantEmail,
                f.MaintenanceAmount,
                f.StatusId,
                f.StatusName,
                f.CreatedAt,
                f.UpdatedAt
            );
        }

        #endregion
    }
}
