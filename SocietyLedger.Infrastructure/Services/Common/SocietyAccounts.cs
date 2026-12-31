using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SocietyLedger.Domain.Constants;
using SocietyLedger.Domain.Exceptions;
using SocietyLedger.Infrastructure.Persistence.Contexts;

namespace SocietyLedger.Infrastructure.Services.Common
{
    /// <summary>Rules about when a society's accounts begin.</summary>
    public static class SocietyAccounts
    {
        /// <summary>True when the opening balance is saved, or the society said it has none.</summary>
        public static Task<bool> HasOpeningBalanceAsync(this AppDbContext db, long societyId) =>
            db.societies.Where(s => s.id == societyId)
                .Select(s => s.opening_balance_confirmed_none
                    || db.adjustments.Any(a => a.society_id == societyId && a.entry_type == EntryTypeCodes.OpeningBalance && !a.is_deleted)
                    || db.society_fund_ledgers.Any(f => f.society_id == societyId && f.entry_type == EntryTypeCodes.OpeningFund && f.is_deleted != true))
                .FirstOrDefaultAsync();

        /// <summary>
        /// True once the opening balance is done. Societies that made entries before this rule existed also count,
        /// so they can go on working.
        /// </summary>
        public static async Task<bool> HasStartedAsync(this AppDbContext db, long societyId) =>
            await db.HasOpeningBalanceAsync(societyId)
            || await db.societies.Where(s => s.id == societyId)
                .Select(s => db.bills.Any(b => b.society_id == societyId && !b.is_deleted)
                    || db.maintenance_payments.Any(p => p.society_id == societyId && !p.is_deleted)
                    || db.expenses.Any(e => e.society_id == societyId && !e.is_deleted))
                .FirstOrDefaultAsync();

        public static void CheckDate(DateOnly date, DateOnly startDate)
        {
            if (date < startDate)
                throw new ValidationException(
                    $"Your accounts start from {startDate.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}. Choose that date or later.");
        }

        public static void CheckStarted(bool hasStarted)
        {
            if (!hasStarted)
                throw new ConflictException("Finish the opening balance first. Then you can add bills, payments and expenses.");
        }
    }
}
