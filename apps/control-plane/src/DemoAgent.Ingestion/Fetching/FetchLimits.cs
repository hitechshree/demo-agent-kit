namespace DemoAgent.Ingestion.Fetching;

/// <summary>Limits for crawling (ADR 0017). Defaults are the production values; tests shrink them.</summary>
internal sealed record FetchLimits
{
    public int MaxBytes { get; init; } = 5 * 1024 * 1024;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    public int MaxRedirects { get; init; } = 5;

    /// <summary>Private, loopback and link-local addresses: local/dev/test only (the fixture app is on 127.0.0.1).</summary>
    public bool AllowPrivateAddresses { get; init; }
}
