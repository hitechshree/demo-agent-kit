using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Hands a queued job to an explore worker through the Orchestrator (ADR 0043) and marks it <c>running</c> when a worker
/// took it, so the dispatch sweep does not offer it twice. The worker then reports progress and the result to
/// <c>/internal/v1/worker/explore-job</c>. A job no worker took stays <c>queued</c> and is offered again by
/// <see cref="ExploreDispatchSweeper"/>.
/// </summary>
public sealed partial class OrchestratorExploreDispatcher(OrchestratorExploreClient client, JobDispatchStore store, TimeProvider clock,
    ILogger<OrchestratorExploreDispatcher> logger) : IExploreDispatcher
{
    public async Task<bool> DispatchAsync(Job job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        var region = await store.RegionOfAsync(job.TenantId, ct).ConfigureAwait(false);
        if (region is null)
        {
            LogNoTenant(logger, job.Id);
            return false;
        }

        var workerId = await client.AssignAsync(job, region, ct).ConfigureAwait(false);
        if (workerId is null)
        {
            LogNoWorker(logger, job.Id, region);
            return false;
        }

        // The worker has the job: record it even if the caller has gone away meanwhile.
        await store.MarkDispatchedAsync(job.Id, clock.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
        LogDispatched(logger, job.Id, job.Kind, workerId);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId} ({Kind}) handed to explore worker {WorkerId}.")]
    private static partial void LogDispatched(ILogger logger, Guid jobId, string kind, string workerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {JobId}: no explore worker ready in {Region}; it stays queued.")]
    private static partial void LogNoWorker(ILogger logger, Guid jobId, string region);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId}: its tenant has no row; not dispatched.")]
    private static partial void LogNoTenant(ILogger logger, Guid jobId);
}
