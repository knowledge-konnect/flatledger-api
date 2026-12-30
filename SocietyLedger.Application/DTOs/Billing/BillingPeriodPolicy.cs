using System.Globalization;

namespace SocietyLedger.Application.DTOs.Billing;

/// <summary>Central India-calendar billing period rules shared by API and billing service.</summary>
public static class BillingPeriodPolicy
{
    private static readonly TimeZoneInfo IndiaTimeZone = ResolveIndiaTimeZone();

    public static string GetPeriod(DateTimeOffset instant) =>
        TimeZoneInfo.ConvertTime(instant, IndiaTimeZone).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>Today's date in India. The server clock is UTC, which is 5½ hours behind.</summary>
    public static DateOnly Today() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, IndiaTimeZone).DateTime);

    public static string GetCurrentPeriod() => GetPeriod(DateTimeOffset.UtcNow);

    public static bool IsValid(string period) =>
        DateTime.TryParseExact(period, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    public static bool IsAllowed(string period, DateTimeOffset instant) =>
        IsValid(period) && string.CompareOrdinal(period, GetPeriod(instant)) <= 0;

    /// <summary>
    /// Returns true when a billing period is not before the society's financial
    /// start month and is not in the future.  The onboarding date is compared at
    /// month granularity because bills are monthly records.
    /// </summary>
    public static bool IsAllowed(string period, DateTimeOffset instant, DateOnly onboardingDate)
    {
        if (!IsAllowed(period, instant))
            return false;

        var onboardingPeriod = onboardingDate.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        return string.CompareOrdinal(period, onboardingPeriod) >= 0;
    }

    private static TimeZoneInfo ResolveIndiaTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"); }
    }
}
