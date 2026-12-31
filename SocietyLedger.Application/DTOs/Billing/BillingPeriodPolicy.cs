using System.Globalization;

namespace SocietyLedger.Application.DTOs.Billing;

/// <summary>Central India-calendar billing period rules shared by API and billing service.</summary>
public static class BillingPeriodPolicy
{
    private static readonly TimeZoneInfo IndiaTimeZone = ResolveIndiaTimeZone();

    public static string GetPeriod(DateTimeOffset instant) =>
        TimeZoneInfo.ConvertTime(instant, IndiaTimeZone).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>Today's date in India. The server clock is UTC, which is 5½ hours behind.</summary>
    public static DateOnly Today() => DateOf(DateTime.UtcNow);

    /// <summary>The date in India at this UTC time.</summary>
    public static DateOnly DateOf(DateTime utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), IndiaTimeZone));

    public static string GetCurrentPeriod() => GetPeriod(DateTimeOffset.UtcNow);

    public static bool IsValid(string period) =>
        DateTime.TryParseExact(period, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    public static bool IsAllowed(string period, DateTimeOffset instant) =>
        IsValid(period) && string.CompareOrdinal(period, GetPeriod(instant)) <= 0;

    /// <summary>
    /// The first month with bills. A society that starts on the 1st bills that month;
    /// one that starts later enters that month's unpaid amounts as old dues instead.
    /// </summary>
    public static string FirstPeriod(DateOnly startDate) =>
        (startDate.Day == 1 ? startDate : startDate.AddMonths(1)).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>Returns true when bills may be made for this month: from the first billed month up to now.</summary>
    public static bool IsAllowed(string period, DateTimeOffset instant, DateOnly onboardingDate)
    {
        if (!IsAllowed(period, instant))
            return false;

        return string.CompareOrdinal(period, FirstPeriod(onboardingDate)) >= 0;
    }

    private static TimeZoneInfo ResolveIndiaTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"); }
    }
}
