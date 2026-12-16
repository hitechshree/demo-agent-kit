namespace DemoAgent.Ingestion.Jobs;

/// <summary>Per-job limits (ADR 0017). Defaults are production values; tests shrink them.</summary>
internal sealed record IngestionLimits
{
    /// <summary>Below RabbitMQ's default 30 min consumer timeout, so a slow job fails cleanly instead of being redelivered.</summary>
    public TimeSpan JobTimeout { get; init; } = TimeSpan.FromMinutes(20);

    public int MaxChunksPerSource { get; init; } = 5000;

    public long MaxFileBytes { get; init; } = 50L * 1024 * 1024;

    public int MaxPagesCap { get; init; } = 5000;

    /// <summary>Total bytes one crawl may download; the crawl stops (keeping what it read) when it is reached.</summary>
    public long MaxCrawlBytes { get; init; } = 200L * 1024 * 1024;
}
