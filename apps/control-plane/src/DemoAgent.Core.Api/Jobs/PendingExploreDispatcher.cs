using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Documented stub (ADR 0031): the Orchestrator has no explore-worker pool yet, so jobs stay <c>queued</c>. An operator
/// can run the job by hand with the worker CLI (<c>python -m demo_agent.explore --job job.json --out out/</c>) and import
/// the draft map it writes through <c>POST /v1/apps/{id}/maps/import</c>.
/// </summary>
public sealed partial class PendingExploreDispatcher(ILogger<PendingExploreDispatcher> logger) : IExploreDispatcher
{
    public Task<bool> DispatchAsync(Job job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        LogPending(logger, job.Id, job.Kind);
        return Task.FromResult(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} ({Kind}) queued: no explore worker pool yet (ADR 0031).")]
    private static partial void LogPending(ILogger logger, Guid jobId, string kind);
}
