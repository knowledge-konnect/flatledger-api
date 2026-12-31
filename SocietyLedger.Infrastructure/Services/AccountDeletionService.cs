using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SocietyLedger.Application.DTOs.Billing;
using SocietyLedger.Application.Interfaces.Services;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Infrastructure.Persistence.Contexts;

namespace SocietyLedger.Infrastructure.Services
{
    /// <summary>
    /// societies.deleted_at is the moment an admin asked. is_deleted becomes true only when the data is gone.
    /// </summary>
    public class AccountDeletionService(AppDbContext db, PasswordHasher hasher, ILogger<AccountDeletionService> logger) : IAccountDeletionService
    {
        private const int WaitDays = 30;

        public async Task<DateOnly?> GetDateAsync(long societyId)
        {
            var askedAt = await db.societies.AsNoTracking()
                .Where(s => s.id == societyId && !s.is_deleted)
                .Select(s => s.deleted_at)
                .FirstOrDefaultAsync();
            return askedAt is { } at ? BillingPeriodPolicy.DateOf(at).AddDays(WaitDays) : null;
        }

        public async Task<DateOnly> RequestAsync(Guid societyPublicId, string? password, long userId)
        {
            var user = await db.users.AsNoTracking().FirstOrDefaultAsync(u => u.id == userId && !u.is_deleted && u.is_active);
            if (user?.password_hash is null || string.IsNullOrEmpty(password) || !hasher.Verify(user.password_hash, password))
                throw new ValidationException("Password is incorrect.");

            // Asking again keeps the first date
            var society = OwnSociety(societyPublicId, user.society_id);
            await society.Where(s => s.deleted_at == null)
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.deleted_at, DateTime.UtcNow));
            logger.LogWarning("User {UserId} asked to delete society {SocietyId}", userId, user.society_id);
            return await GetDateAsync(user.society_id) is { } date && await society.AnyAsync()
                ? date
                : throw new NotFoundException("Society", societyPublicId.ToString());
        }

        public async Task CancelAsync(Guid societyPublicId, long userId)
        {
            var societyId = await db.users.AsNoTracking().Where(u => u.id == userId && !u.is_deleted).Select(u => u.society_id).FirstOrDefaultAsync();
            var kept = await OwnSociety(societyPublicId, societyId)
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.deleted_at, (DateTime?)null));
            if (kept == 0) throw new NotFoundException("Society", societyPublicId.ToString());
            logger.LogWarning("User {UserId} stopped the deletion of society {SocietyId}", userId, societyId);
        }

        public async Task<int> DeleteDueAsync(CancellationToken ct = default)
        {
            // Counted in calendar days in India, so it matches the date shown to the admin
            var lastAskedOn = BillingPeriodPolicy.Today().AddDays(-WaitDays);
            var asked = await db.societies.AsNoTracking()
                .Where(s => !s.is_deleted && s.deleted_at != null)
                .Select(s => new { s.id, s.deleted_at })
                .ToListAsync(ct);

            var deleted = 0;
            foreach (var society in asked.Where(s => BillingPeriodPolicy.DateOf(s.deleted_at!.Value) <= lastAskedOn))
            {
                try
                {
                    if (await DeleteAsync(society.id, society.deleted_at!.Value, ct)) deleted++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Society {SocietyId} could not be deleted; trying again tomorrow", society.id);
                }
            }
            return deleted;
        }

        private IQueryable<Persistence.Entities.society> OwnSociety(Guid publicId, long societyId) =>
            db.societies.Where(s => s.public_id == publicId && s.id == societyId && !s.is_deleted);

        // Removes the society's records. FlatLedger's own invoices and plan payments must be kept for tax,
        // so the society and user rows they point to stay, with every personal detail removed.
        private async Task<bool> DeleteAsync(long id, DateTime askedAt, CancellationToken ct)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            // Also locks the row, so an admin cannot stop it halfway. No row: it was stopped just now.
            var found = await db.Database.ExecuteSqlAsync($"""
                UPDATE societies SET is_deleted = true, name = 'Deleted society', address = NULL, city = NULL, state = NULL,
                       pincode = NULL, settings = NULL, updated_at = now()
                WHERE id = {id} AND NOT is_deleted AND deleted_at = {askedAt}
                """, ct);
            if (found == 0) return false;

            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM contact_requests WHERE lower(email) IN (SELECT lower(email) FROM users WHERE society_id = {id} AND email <> '');
                DELETE FROM notification_preferences WHERE user_id IN (SELECT id FROM users WHERE society_id = {id});
                DELETE FROM password_reset_tokens WHERE user_id IN (SELECT id FROM users WHERE society_id = {id});
                DELETE FROM refresh_tokens WHERE user_id IN (SELECT id FROM users WHERE society_id = {id});
                DELETE FROM email_notification_logs WHERE society_id = {id};
                DELETE FROM audit_logs WHERE society_id = {id};
                DELETE FROM society_fund_ledger WHERE society_id = {id};
                DELETE FROM maintenance_payments WHERE society_id = {id};
                DELETE FROM adjustments WHERE society_id = {id};
                DELETE FROM expenses WHERE society_id = {id};
                UPDATE payments SET bill_id = NULL, flat_id = NULL WHERE society_id = {id};
                DELETE FROM bills WHERE society_id = {id};
                DELETE FROM flats WHERE society_id = {id};
                DELETE FROM maintenance_config WHERE society_id = {id};
                UPDATE users SET name = 'Deleted', email = NULL, mobile = NULL, username = NULL, password_hash = NULL,
                       password_reset_token_hash = NULL, is_active = false, is_deleted = true, deleted_at = now(), updated_at = now()
                WHERE society_id = {id};
                """, ct);

            await transaction.CommitAsync(ct);
            logger.LogWarning("Society {SocietyId} was deleted", id);
            return true;
        }
    }
}
