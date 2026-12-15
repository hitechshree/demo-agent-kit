namespace DemoAgent.Shared.Telemetry;

/// <summary>Histogram bucket boundaries shared by every service (ADR 0022).</summary>
public static class MetricBuckets
{
    /// <summary>Milliseconds: fine around the 1.2 s / 1.5 s voice targets, coarse above 5 s.</summary>
    public static IReadOnlyList<double> Milliseconds { get; } =
        [25, 50, 100, 200, 300, 400, 500, 600, 800, 1000, 1200, 1500, 2000, 2500, 3000, 4000, 5000, 7500, 10000, 20000, 30000];

    /// <summary>Percent of one CPU (a worker may use several, so up to 400).</summary>
    public static IReadOnlyList<double> Percent { get; } = [5, 10, 25, 50, 75, 100, 150, 200, 300, 400];

    /// <summary>Megabytes of worker memory.</summary>
    public static IReadOnlyList<double> Megabytes { get; } = [128, 256, 512, 768, 1024, 1536, 2048, 3072, 4096, 6144];
}
