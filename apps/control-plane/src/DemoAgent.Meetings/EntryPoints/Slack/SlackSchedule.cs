namespace DemoAgent.Meetings.EntryPoints.Slack;

/// <summary>Turns "at HH:MM" into an instant in the workspace's time zone (entry_settings.slack_timezone).</summary>
public static class SlackSchedule
{
    /// <summary>A time up to this far in the past still means today (the meeting just started).</summary>
    public static readonly TimeSpan JustPassed = TimeSpan.FromMinutes(5);

    public static TimeZoneInfo Zone(string? timezone)
    {
        try
        {
            return string.IsNullOrWhiteSpace(timezone) ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(timezone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    public static bool IsKnownZone(string timezone) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(timezone, out _);

    /// <summary>The next occurrence of <paramref name="at"/> local time: today, or tomorrow when it passed already.</summary>
    public static DateTimeOffset NextOccurrence(TimeOnly at, TimeZoneInfo zone, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var candidate = ToInstant(DateOnly.FromDateTime(localNow.DateTime).ToDateTime(at), zone);
        return candidate < now - JustPassed ? ToInstant(DateOnly.FromDateTime(localNow.DateTime).AddDays(1).ToDateTime(at), zone) : candidate;
    }

    private static DateTimeOffset ToInstant(DateTime local, TimeZoneInfo zone)
    {
        // A wall time skipped by a DST change moves forward by the gap.
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(30);
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }
}
