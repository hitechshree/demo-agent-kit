using System.Globalization;

namespace DemoAgent.Core.Api.Retention;

/// <summary>RETENTION_JOB_ENABLED (default false) and RETENTION_INTERVAL_HOURS (1-168, default 24).</summary>
public sealed record RetentionOptions(bool Enabled, TimeSpan Interval)
{
    public const int DefaultIntervalHours = 24;

    public static RetentionOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var enabledRaw = configuration["RETENTION_JOB_ENABLED"];
        var enabled = enabledRaw is "1" || string.Equals(enabledRaw, "true", StringComparison.OrdinalIgnoreCase);
        var hoursRaw = configuration["RETENTION_INTERVAL_HOURS"];
        var hours = DefaultIntervalHours;
        if (!string.IsNullOrWhiteSpace(hoursRaw)
            && (!int.TryParse(hoursRaw, NumberStyles.None, CultureInfo.InvariantCulture, out hours) || hours is < 1 or > 168))
        {
            throw new InvalidOperationException("RETENTION_INTERVAL_HOURS must be a whole number from 1 to 168.");
        }

        return new RetentionOptions(enabled, TimeSpan.FromHours(hours));
    }
}
