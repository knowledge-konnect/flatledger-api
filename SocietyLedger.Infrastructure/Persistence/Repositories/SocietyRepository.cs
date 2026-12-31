using Microsoft.EntityFrameworkCore;
using SocietyLedger.Infrastructure.Services.Common;
using SocietyLedger.Application.Interfaces.Repositories;
using SocietyLedger.Domain.Entities;
using SocietyLedger.Infrastructure.Persistence.Contexts;
using SocietyLedger.Infrastructure.Persistence.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace SocietyLedger.Infrastructure.Persistence.Repositories
{
    public class SocietyRepository : ISocietyRepository
    {
        private readonly AppDbContext _db;
        public SocietyRepository(AppDbContext db) => _db = db;

        public async Task AddAsync(Society society)
        {
            var entity = society.ToEntity();

            await _db.societies.AddAsync(entity);

            await _db.SaveChangesAsync();

            // Use reflection to set protected properties
            var setId = typeof(BaseEntity).GetMethod("SetId", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            setId?.Invoke(society, new object[] { entity.id });

            var setPublicId = typeof(BaseEntity).GetMethod("SetPublicId", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            setPublicId?.Invoke(society, new object[] { entity.public_id });
        }

        public async Task<Society?> GetByIdAsync(long id)
        {
            var entity = await _db.societies
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.id == id);

            return entity?.ToDomain();
        }

        public async Task<Society?> GetByPublicIdAsync(Guid publicId)
        {
            var entity = await _db.societies
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.public_id == publicId);

            return entity?.ToDomain();
        }

        public async Task<Society?> UpdateProfileAsync(Guid publicId, string name, string? address, string? city,
            string? state, string? country, string? pincode)
        {
            var entity = await _db.societies.FirstOrDefaultAsync(s => s.public_id == publicId && !s.is_deleted);
            if (entity is null) return null;

            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Society name cannot be empty.", nameof(name));

            entity.name = name.Trim();
            entity.address = address;
            entity.city = city;
            entity.state = state;
            entity.pincode = pincode;
            entity.updated_at = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            return entity.ToDomain();
        }

        public async Task SaveChangesAsync() => await _db.SaveChangesAsync();

        public async Task<DateOnly?> GetOnboardingDateAsync(long societyId)
        {
            var value = await _db.societies
                .AsNoTracking()
                .Where(s => s.id == societyId && !s.is_deleted)
                .Select(s => (DateOnly?)s.onboarding_date)
                .FirstOrDefaultAsync();
            return value;
        }

        public Task<bool> HasStartedAsync(long societyId) => SocietyAccounts.HasStartedAsync(_db, societyId);

        public Task SetOnboardingDateAsync(long societyId, DateOnly startDate) =>
            _db.societies.Where(s => s.id == societyId)
                .ExecuteUpdateAsync(x => x
                    .SetProperty(s => s.onboarding_date, startDate)
                    .SetProperty(s => s.updated_at, DateTime.UtcNow));

        public async Task<long?> GetSocietyIdByUserIdAsync(long userId)
        {
            return await _db.users
                .AsNoTracking()
                .Where(u => u.id == userId && !u.is_deleted)
                .Select(u => (long?)u.society_id)
                .FirstOrDefaultAsync();
        }

        public async Task<int> CountActiveFlatsBySocietyAsync(long societyId)
        {
            return await _db.flats
                .AsNoTracking()
                .CountAsync(f => f.society_id == societyId && !f.is_deleted);
        }

        public async Task<IReadOnlyList<long>> GetAllActiveIdsAsync()
        {
            return await _db.societies
                .AsNoTracking()
                .Where(s => !s.is_deleted)
                .Select(s => s.id)
                .ToListAsync();
        }

        public async Task<IReadOnlyDictionary<long, DateOnly>> GetAllActiveOnboardingDatesAsync()
        {
            return await _db.societies
                .AsNoTracking()
                .Where(s => !s.is_deleted)
                .ToDictionaryAsync(s => s.id, s => s.onboarding_date);
        }
    }
}
