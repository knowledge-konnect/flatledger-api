using SocietyLedger.Application.DTOs.Billing;
using Xunit;

namespace SocietyLedger.Tests;

public sealed class BillingPeriodPolicyTests
{
    [Theory]
    [InlineData("2026-01-31T18:29:59+00:00", "2026-01")]
    [InlineData("2026-01-31T18:30:00+00:00", "2026-02")]
    [InlineData("2026-12-31T18:30:00+00:00", "2027-01")]
    public void Period_UsesIndiaCalendar(string utc, string expected)
    {
        Assert.Equal(expected, BillingPeriodPolicy.GetPeriod(DateTimeOffset.Parse(utc)));
    }

    [Theory]
    [InlineData("2026-02", true)]
    [InlineData("2026-03", false)]
    [InlineData("2026-2", false)]
    [InlineData("not-a-period", false)]
    public void AllowedPeriod_RejectsFutureAndMalformedValues(string period, bool expected)
    {
        var instant = DateTimeOffset.Parse("2026-02-01T00:00:00+00:00");
        Assert.Equal(expected, BillingPeriodPolicy.IsAllowed(period, instant));
    }

    [Theory]
    [InlineData("2026-01", "2026-02-15", false)]
    [InlineData("2026-02", "2026-02-15", false)] // starts mid-month, so the first bill is for March
    [InlineData("2026-02", "2026-02-01", true)]
    [InlineData("2026-03", "2026-02-15", false)]
    public void AllowedPeriod_RespectsOnboardingMonth(string period, string onboardingDate, bool expected)
    {
        var instant = DateTimeOffset.Parse("2026-02-15T00:00:00+00:00");
        Assert.Equal(expected, BillingPeriodPolicy.IsAllowed(period, instant, DateOnly.Parse(onboardingDate)));
    }
}
