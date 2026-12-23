namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Progress of a running job as GET /v1/jobs/{id} shows it (same fields as the worker's <c>ExploreProgress</c>, plus
/// <see cref="Percent"/>, computed here). Values from a worker are clamped: a worker is only trusted as far as the bounds
/// below.
/// </summary>
public sealed record JobProgress(
    int PagesVisited, int PatternsFound, int PagesQueued, int? EtaSeconds, double? PagesPerHour, int MaxPages, int? Percent = null)
{
    public const int MaxPagesCap = 5000;
    public const int MaxEtaSeconds = 24 * 3600;

    public JobProgress Clamped() => new(
        Math.Clamp(PagesVisited, 0, MaxPagesCap),
        Math.Clamp(PatternsFound, 0, MaxPagesCap),
        Math.Clamp(PagesQueued, 0, 100_000),
        EtaSeconds is null ? null : Math.Clamp(EtaSeconds.Value, 0, MaxEtaSeconds),
        PagesPerHour is null || double.IsNaN(PagesPerHour.Value) ? null : Math.Clamp(PagesPerHour.Value, 0, 1_000_000),
        Math.Clamp(MaxPages, 1, MaxPagesCap),
        Percent is null ? null : Math.Clamp(Percent.Value, 0, 100));

    /// <summary>
    /// Clamped, with the share of the page budget done: pages visited out of what can still be visited (the page cap, or
    /// visited + queued when the app is smaller). 100 only once the job succeeded; a running job shows at most 99.
    /// </summary>
    public JobProgress ForStatus(string status)
    {
        var c = Clamped();
        if (status == Data.Entities.JobStatuses.Succeeded)
        {
            return c with { Percent = 100, PagesQueued = 0, EtaSeconds = 0 };
        }

        var expected = Math.Min(c.MaxPages, c.PagesVisited + c.PagesQueued);
        var percent = expected == 0 ? 0 : (int)(100L * c.PagesVisited / expected);
        return c with { Percent = Math.Min(99, percent) };
    }
}
