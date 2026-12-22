using System.Globalization;

namespace DemoAgent.Ingestion.Sweeping;

/// <summary>
/// Settings of the stuck-ingestion sweeper (ADR 0047): INGEST_STUCK_TIMEOUT_MINUTES (default 30) and
/// INGEST_STUCK_MAX_RETRIES (default 3). The timeout must exceed the job cap (<see cref="Jobs.IngestionLimits.JobTimeout"/>)
/// so a run that is merely slow is never swept while it is still working.
/// </summary>
internal sealed record IngestSweepOptions
{
    public const int DefaultStuckTimeoutMinutes = 30;
    public const int DefaultMaxRetries = 3;
    public const int MaxStuckTimeoutMinutes = 24 * 60;
    public const int MaxRetriesLimit = 20;

    /// <summary>The longest a sweep waits before the next one, whatever the timeout.</summary>
    public static readonly TimeSpan MaxInterval = TimeSpan.FromMinutes(5);

    public TimeSpan StuckTimeout { get; init; } = TimeSpan.FromMinutes(DefaultStuckTimeoutMinutes);

    /// <summary>Resets (re-enqueues) per source before it is marked <c>error</c>.</summary>
    public int MaxRetries { get; init; } = DefaultMaxRetries;

    /// <summary>Sources handled per sweep; the rest wait for the next one.</summary>
    public int BatchSize { get; init; } = 100;

    /// <summary>Half the timeout, at most <see cref="MaxInterval"/>.</summary>
    public TimeSpan Interval => StuckTimeout / 2 < MaxInterval ? StuckTimeout / 2 : MaxInterval;

    public static IngestSweepOptions FromConfiguration(IConfiguration configuration, TimeSpan jobTimeout)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var minutes = ReadInt(configuration, "INGEST_STUCK_TIMEOUT_MINUTES", DefaultStuckTimeoutMinutes, 1, MaxStuckTimeoutMinutes);
        if (TimeSpan.FromMinutes(minutes) <= jobTimeout)
        {
            throw new InvalidOperationException(
                $"INGEST_STUCK_TIMEOUT_MINUTES must be more than the {jobTimeout.TotalMinutes:0} minute ingestion job cap.");
        }

        return new IngestSweepOptions
        {
            StuckTimeout = TimeSpan.FromMinutes(minutes),
            MaxRetries = ReadInt(configuration, "INGEST_STUCK_MAX_RETRIES", DefaultMaxRetries, 0, MaxRetriesLimit),
        };
    }

    private static int ReadInt(IConfiguration configuration, string name, int fallback, int min, int max)
    {
        var raw = configuration[name];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw new InvalidOperationException($"{name} must be a whole number from {min} to {max}.");
    }
}
