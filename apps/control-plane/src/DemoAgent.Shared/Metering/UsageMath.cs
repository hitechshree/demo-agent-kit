namespace DemoAgent.Shared.Metering;

/// <summary>
/// The metering arithmetic shared by Core.Api and PostProcessing (ADR 0027): a session counts in the UTC month it ended
/// in, its minutes are its duration rounded up to whole minutes, alerts fire at 80 % and 100 % of the allowance.
/// </summary>
public static class UsageMath
{
    public const int WarningPercent = 80;
    public const int ReachedPercent = 100;

    /// <summary>First day of the UTC month of <paramref name="at"/> (the key of core.usage_monthly).</summary>
    public static DateOnly MonthOf(DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        return new DateOnly(utc.Year, utc.Month, 1);
    }

    /// <summary>Billed minutes of one session: the duration rounded up to whole minutes; none without a duration.</summary>
    public static int BilledMinutes(int? durationSeconds) =>
        durationSeconds is > 0 and var s ? (int)Math.Ceiling(s / 60m) : 0;

    /// <summary>Whole percent of the allowance used (floored). An allowance of 0 counts as fully used.</summary>
    public static int Percent(decimal minutesUsed, int allowance)
    {
        if (allowance <= 0)
        {
            return ReachedPercent;
        }

        return (int)Math.Floor(Math.Max(0m, minutesUsed) * 100m / allowance);
    }

    public static UsageAlertLevel Level(decimal minutesUsed, int allowance) => Percent(minutesUsed, allowance) switch
    {
        >= ReachedPercent => UsageAlertLevel.Reached,
        >= WarningPercent => UsageAlertLevel.Warning,
        _ => UsageAlertLevel.None,
    };

    /// <summary>True when a tenant with the hard stop on may not start another session.</summary>
    public static bool IsExhausted(decimal minutesUsed, int allowance) => minutesUsed >= allowance;

    /// <summary>The wire name of a level: <c>none</c>, <c>warning</c> or <c>reached</c>.</summary>
    public static string Wire(UsageAlertLevel level) => level switch
    {
        UsageAlertLevel.Reached => "reached",
        UsageAlertLevel.Warning => "warning",
        _ => "none",
    };
}
