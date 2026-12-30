using Microsoft.EntityFrameworkCore;
using Serilog.Sinks.File;
using SocietyLedger.Application.DTOs.MaintenancePayment;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Infrastructure.Persistence.Contexts;
using SocietyLedger.Infrastructure.Persistence.Entities;
using SocietyLedger.Infrastructure.Persistence.Extensions;

namespace SocietyLedger.Infrastructure.Persistence.Repositories
{
    public class MaintenancePaymentRepository : IMaintenancePaymentRepository
    {
        private readonly AppDbContext _db;

        public MaintenancePaymentRepository(AppDbContext db)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
        }

        public async Task<MaintenancePaymentEntity?> GetByPublicIdAsync(Guid publicId, long societyId)
        {
            var payment = await _db.maintenance_payments
                .ForSociety(societyId)
                .Include(mp => mp.flat)
                .Include(mp => mp.payment_mode)
                .Include(mp => mp.recorded_byNavigation)
                .Include(mp => mp.society)
                .Include(mp => mp.bill)
                .AsNoTracking()
                .FirstOrDefaultAsync(mp => mp.public_id == publicId);

            return payment != null ? MapToDto(payment) : null;
        }

        public async Task<IEnumerable<MaintenancePaymentEntity>> GetBySocietyIdAsync(long societyId, string? period = null)
        {
            var query = _db.maintenance_payments
                .ForSociety(societyId)
                .Where(mp => mp.reversed_at == null)
                .AsQueryable();

            if (!string.IsNullOrWhiteSpace(period)
                && DateTime.TryParseExact(period + "-01", "yyyy-MM-dd", null,
                    System.Globalization.DateTimeStyles.None, out var periodStartLocal))
            {
                var periodStart = DateTime.SpecifyKind(periodStartLocal, DateTimeKind.Utc);
                var periodEnd = DateTime.SpecifyKind(periodStartLocal.AddMonths(1), DateTimeKind.Utc);
                query = query.Where(mp => mp.payment_date >= periodStart && mp.payment_date < periodEnd);
            }

            var payments = await query
                .OrderByDescending(mp => mp.payment_date)
                .Select(mp => new MaintenancePaymentEntity
                {
                    PublicId = mp.public_id,
                    ReceiptId = mp.receipt_id,
                    SocietyId = mp.society_id,
                    SocietyPublicId = mp.society != null ? mp.society.public_id : Guid.Empty,
                    FlatPublicId = mp.flat != null ? mp.flat.public_id : Guid.Empty,
                    FlatNumber = mp.flat != null ? mp.flat.flat_no : null,
                    Amount = mp.amount,
                    PaymentDate = mp.payment_date,
                    PaymentModeId = mp.payment_mode_id,
                    PaymentModeName = mp.payment_mode != null ? mp.payment_mode.display_name : null,
                    ReferenceNumber = mp.reference_number,
                    ReceiptUrl = mp.receipt_url,
                    Notes = mp.notes,
                    Category = mp.category,
                    RecordedBy = mp.recorded_by,
                    RecordedByName = mp.recorded_byNavigation != null ? mp.recorded_byNavigation.name : null,
                    CreatedAt = mp.created_at,
                    BillPublicId = mp.bill != null ? mp.bill.public_id : null,
                    Period = mp.bill != null ? mp.bill.period : mp.payment_date.ToString("yyyy-MM"),
                    OutstandingAfterPayment = mp.outstanding_after_payment
                    ,
                    ReversedAt = mp.reversed_at,
                    ReversedBy = mp.reversed_by,
                    ReversalReason = mp.reversal_reason
                })
                .AsNoTracking()
                .ToListAsync();

            var receiptTotals = payments
                .GroupBy(p => p.ReceiptId ?? p.PublicId)
                .ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
            return payments.Select(p => p with { CashReceived = receiptTotals[p.ReceiptId ?? p.PublicId] });
        }

        public async Task<IEnumerable<MaintenancePaymentEntity>> GetBySocietyIdAsync(long societyId, string? period, int page, int pageSize)
        {
            var query = _db.maintenance_payments
                .ForSociety(societyId)
                .Where(mp => mp.reversed_at == null)
                .AsQueryable();

            if (!string.IsNullOrWhiteSpace(period)
                && DateTime.TryParseExact(period + "-01", "yyyy-MM-dd", null,
                    System.Globalization.DateTimeStyles.None, out var periodStart))
            {
                var periodStartUtc = new DateTime(periodStart.Year, periodStart.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                var periodEndUtc = periodStartUtc.AddMonths(1);
                query = query.Where(mp => mp.payment_date >= periodStartUtc && mp.payment_date < periodEndUtc);
            }

            page = Math.Max(page, 1);
            pageSize = Math.Max(pageSize, 1);

            var payments = await query
                .Include(mp => mp.flat)
                .Include(mp => mp.payment_mode)
                .Include(mp => mp.recorded_byNavigation)
                .Include(mp => mp.society)
                .Include(mp => mp.bill)
                .OrderByDescending(mp => mp.payment_date)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .AsNoTracking()
                .ToListAsync();

            return payments.Select(MapToDto);
        }

        public async Task<IEnumerable<MaintenancePaymentEntity>> GetByFlatPublicIdAsync(Guid flatPublicId)
        {
            var payments = await _db.maintenance_payments
                .Include(mp => mp.flat)
                .Include(mp => mp.payment_mode)
                .Include(mp => mp.recorded_byNavigation)
                .Include(mp => mp.society)
                .Include(mp => mp.bill)
                .Where(mp => mp.flat!.public_id == flatPublicId && !mp.is_deleted && mp.reversed_at == null)
                .OrderByDescending(mp => mp.payment_date)
                .AsNoTracking()
                .ToListAsync();

            var mapped = payments.Select(MapToDto).ToList();
            var receiptTotals = mapped
                .GroupBy(p => p.ReceiptId ?? p.PublicId)
                .ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
            return mapped.Select(p => p with { CashReceived = receiptTotals[p.ReceiptId ?? p.PublicId] });
        }

        public async Task<IEnumerable<MaintenancePaymentEntity>> GetByFlatPublicIdAsync(Guid flatPublicId, long societyId)
        {
            var payments = await _db.maintenance_payments
                .ForSociety(societyId)
                .Include(mp => mp.flat)
                .Include(mp => mp.payment_mode)
                .Include(mp => mp.recorded_byNavigation)
                .Include(mp => mp.society)
                .Include(mp => mp.bill)
                .Where(mp => mp.flat!.public_id == flatPublicId && !mp.is_deleted && mp.reversed_at == null)
                .OrderByDescending(mp => mp.payment_date)
                .AsNoTracking()
                .ToListAsync();

            return payments.Select(MapToDto);
        }

        public async Task<MaintenancePaymentEntity> CreateAsync(MaintenancePaymentEntity payment)
        {
            if (payment == null) throw new ArgumentNullException(nameof(payment));

            // Get flat internal id from public_id
            var flat = await _db.flats
                .ForSociety(payment.SocietyId)
                .FirstOrDefaultAsync(f => f.public_id == payment.FlatPublicId);

            if (flat == null)
                throw new InvalidOperationException($"Flat with PublicId {payment.FlatPublicId} not found in society {payment.SocietyId}");

            var entity = new maintenance_payment
            {
                society_id = payment.SocietyId,
                flat_id = flat.id,
                amount = payment.Amount,
                payment_date = payment.PaymentDate,
                payment_mode_id = payment.PaymentModeId,
                reference_number = payment.ReferenceNumber,
                receipt_url = payment.ReceiptUrl,
                notes = payment.Notes,
                category = payment.Category,
                recorded_by = payment.RecordedBy,
                public_id = Guid.NewGuid(),
                created_at = DateTime.UtcNow
            };

            _db.maintenance_payments.Add(entity);
            await _db.SaveChangesAsync();

            return new MaintenancePaymentEntity
            {
                PublicId = entity.public_id,
                SocietyId = entity.society_id,
                SocietyPublicId = payment.SocietyPublicId,
                FlatPublicId = flat.public_id,
                FlatNumber = payment.FlatNumber,
                Amount = entity.amount,
                PaymentDate = entity.payment_date,
                PaymentModeId = entity.payment_mode_id,
                PaymentModeName = payment.PaymentModeName,
                ReferenceNumber = entity.reference_number,
                ReceiptUrl = entity.receipt_url,
                Notes = entity.notes,
                Category = entity.category,
                RecordedBy = entity.recorded_by,
                RecordedByName = payment.RecordedByName,
                CreatedAt = entity.created_at
            };
        }

        public async Task UpdateByPublicIdAsync(Guid publicId, long societyId, Action<MaintenancePaymentEntity> updateAction)
        {
            var payment = await _db.maintenance_payments
                .ForSociety(societyId)
                .FirstOrDefaultAsync(mp => mp.public_id == publicId);

            if (payment == null)
                throw new InvalidOperationException($"Maintenance payment with PublicId {publicId} not found in society {societyId}");

            // Load current state as DTO
            var paymentDto = new MaintenancePaymentEntity
            {
                PublicId = payment.public_id,
                ReceiptId = payment.receipt_id,
                SocietyId = payment.society_id,
                FlatPublicId = Guid.Empty, // Will be loaded if needed
                Amount = payment.amount,
                PaymentDate = payment.payment_date,
                PaymentModeId = payment.payment_mode_id,
                ReferenceNumber = payment.reference_number,
                ReceiptUrl = payment.receipt_url,
                Notes = payment.notes,
                Category = payment.category,
                RecordedBy = payment.recorded_by,
                RecordedByName = payment.recorded_byNavigation != null ? payment.recorded_byNavigation.name : null,
                CreatedAt = payment.created_at
            };

            // Apply updates
            updateAction(paymentDto);

            // Update entity
            payment.amount = paymentDto.Amount;
            payment.payment_date = paymentDto.PaymentDate;
            payment.payment_mode_id = paymentDto.PaymentModeId;
            payment.reference_number = paymentDto.ReferenceNumber;
            payment.receipt_url = paymentDto.ReceiptUrl;
            payment.notes = paymentDto.Notes;
            payment.category = paymentDto.Category;

            _db.maintenance_payments.Update(payment);
            await _db.SaveChangesAsync();
        }

        public async Task DeleteByPublicIdAsync(Guid publicId, long societyId)
        {
            var payment = await _db.maintenance_payments
                .ForSociety(societyId)
                .FirstOrDefaultAsync(mp => mp.public_id == publicId);

            if (payment != null)
            {
                payment.is_deleted = true;
                payment.deleted_at = DateTime.UtcNow;
                await _db.SaveChangesAsync();
            }
        }

        public async Task<IReadOnlyList<PaymentLedgerEntry>> GetByFlatIdForLedgerAsync(long flatId, long societyId, DateTime? startDate, DateTime? endDate)
        {
            var query = _db.maintenance_payments
                .AsNoTracking()
                .Where(p => p.flat_id == flatId && p.society_id == societyId
                         && !p.is_deleted && p.reversed_at == null);
            if (startDate.HasValue) query = query.Where(p => p.payment_date >= startDate.Value);
            if (endDate.HasValue) query = query.Where(p => p.payment_date <= endDate.Value);

            return await query
                .OrderBy(p => p.payment_date)
                .Select(p => new PaymentLedgerEntry(p.payment_date, p.amount, p.notes, p.reference_number))
                .ToListAsync();
        }

        public async Task<decimal> GetTotalAmountBeforeDateAsync(long flatId, long societyId, DateTime before)
        {
            return await _db.maintenance_payments
                .Where(p => p.flat_id == flatId && p.society_id == societyId
                         && p.payment_date < before && !p.is_deleted && p.reversed_at == null)
                .SumAsync(p => (decimal?)p.amount) ?? 0m;
        }

        public async Task<decimal> GetTotalPaidByFlatIdAsync(long flatId, long societyId)
        {
            return await _db.maintenance_payments
                .Where(p => p.flat_id == flatId && p.society_id == societyId
                         && !p.is_deleted && p.reversed_at == null)
                .SumAsync(p => (decimal?)p.amount) ?? 0m;
        }

        private MaintenancePaymentEntity MapToDto(maintenance_payment payment)
        {
            return new MaintenancePaymentEntity
            {
                PublicId = payment.public_id,
                ReceiptId = payment.receipt_id,
                Category = payment.category,
                SocietyId = payment.society_id,
                SocietyPublicId = payment.society?.public_id ?? Guid.Empty,
                FlatPublicId = payment.flat?.public_id ?? Guid.Empty,
                FlatNumber = payment.flat?.flat_no,
                Amount = payment.amount,
                PaymentDate = payment.payment_date,
                PaymentModeId = payment.payment_mode_id,
                PaymentModeCode = payment.payment_mode?.code,
                PaymentModeName = payment.payment_mode?.display_name,
                ReferenceNumber = payment.reference_number,
                ReceiptUrl = payment.receipt_url,
                Notes = payment.notes,
                RecordedBy = payment.recorded_by,
                RecordedByName = payment.recorded_byNavigation?.name,
                CreatedAt = payment.created_at,
                BillPublicId = payment.bill?.public_id,
                Period = payment.bill?.period,
                OutstandingAfterPayment = payment.outstanding_after_payment
                ,
                ReversedAt = payment.reversed_at,
                ReversedBy = payment.reversed_by,
                ReversalReason = payment.reversal_reason
            };
        }
    }
}
