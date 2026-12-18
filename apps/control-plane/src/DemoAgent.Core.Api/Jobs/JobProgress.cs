namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Progress of a running job as GET /v1/jobs/{id} shows it (same fields as the worker's <c>ExploreProgress</c>).
/// Values from a worker are clamped: a worker is only trusted as far as the bounds below.
/// </summary>
public sealed record JobProgress(
    int PagesVisited, int PatternsFound, int PagesQueued, int? EtaSeconds, double? PagesPerHour, int MaxPages)
{
    public const int MaxPagesCap = 5000;
    public const int MaxEtaSeconds = 24 * 3600;

    public JobProgress Clamped() => new(
        Math.Clamp(PagesVisited, 0, MaxPagesCap),
        Math.Clamp(PatternsFound, 0, MaxPagesCap),
        Math.Clamp(PagesQueued, 0, 100_000),
        EtaSeconds is null ? null : Math.Clamp(EtaSeconds.Value, 0, MaxEtaSeconds),
        PagesPerHour is null || double.IsNaN(PagesPerHour.Value) ? null : Math.Clamp(PagesPerHour.Value, 0, 1_000_000),
        Math.Clamp(MaxPages, 1, MaxPagesCap));
}
