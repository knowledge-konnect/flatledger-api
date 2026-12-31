using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using SocietyLedger.Application.DTOs.Billing;
using SocietyLedger.Domain.Entities;
using SocietyLedger.Infrastructure.Persistence.Contexts;
using SocietyLedger.Infrastructure.Persistence.Entities;
using SocietyLedger.Infrastructure.Services;
using SocietyLedger.Infrastructure.Services.Common;
using Xunit;

namespace SocietyLedger.Tests;

public sealed class BillingServiceGenerationTests
{
    [Fact]
    public async Task Generation_UsesFlatOverrideThenSocietyDefault_AndRetrySkipsExisting()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        await using var db = new AppDbContext(options);
        db.societies.Add(new society
        {
            id = 10,
            public_id = Guid.NewGuid(),
            name = "Test Society",
            currency = "INR",
            default_maintenance_cycle = "monthly",
            onboarding_date = DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(-1),
            opening_balance_confirmed_none = true
        });
        db.flats.AddRange(
            NewFlat(1, "A-1", 125m),
            NewFlat(2, "A-2", 0m),
            NewFlat(3, "A-3", 300m, deleted: true));
        db.maintenance_configs.Add(new maintenance_config { id = 1, public_id = Guid.NewGuid(), society_id = 10, default_monthly_charge = 80m });
        await db.SaveChangesAsync();

        var service = new BillingService(db, new StubUserContext(), NullLogger<BillingService>.Instance);
        var period = DateTime.ParseExact(BillingPeriodPolicy.GetCurrentPeriod(), "yyyy-MM", null);
        var first = await service.GenerateMonthlyBillsAsync(period);

        Assert.True(first.Success);
        Assert.Equal(2, first.TotalFlatsProcessed);
        Assert.Equal(2, first.BillsCreated);
        Assert.Equal(205m, first.TotalBilledAmount);
        Assert.Equal(new[] { 125m, 80m }, await db.bills.OrderBy(b => b.flat_id).Select(b => b.amount).ToArrayAsync());

        var retry = await service.GenerateMonthlyBillsAsync(period);
        Assert.Equal(0, retry.BillsCreated);
        Assert.Equal(2, retry.ExistingBills);
        Assert.Equal(2, await db.bills.CountAsync());
    }

    private static flat NewFlat(long id, string number, decimal amount, bool deleted = false) => new()
    {
        id = id,
        public_id = Guid.NewGuid(),
        society_id = 10,
        flat_no = number,
        maintenance_amount = amount,
        is_deleted = deleted
    };

    private sealed class StubUserContext : IUserContext
    {
        public Task<(User User, long SocietyId)> GetUserContextAsync(long userId) => throw new NotSupportedException();
        public Task<long> GetSocietyIdAsync(long userId) => Task.FromResult(10L);
        public void Forget(long userId) { }
    }
}
