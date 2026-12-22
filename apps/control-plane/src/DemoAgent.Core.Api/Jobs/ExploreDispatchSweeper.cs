using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Tenancy;
using Npgsql;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Keeps explore and replay jobs moving (ADR 0043), every <see cref="Interval"/>: fails jobs still queued after
/// <see cref="QueuedExpiry"/> (no explore worker took them; without this the one-active-job-per-app index answered 409
/// to every later explore), offers the other queued jobs again (none was ready, or the Orchestrator was down; skipped
/// with the local stub dispatcher), and fails running jobs whose worker sent nothing for <see cref="StaleAfter"/> (the
/// worker died; it reports at least every 30 s). Failures go through the recorder, which raises the "job failed" alert.
/// </summary>
public sealed partial class ExploreDispatchSweeper(JobDispatchStore store, IExploreDispatcher dispatcher, IServiceScopeFactory scopes,
    TimeProvider clock, ILogger<ExploreDispatchSweeper> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan QueuedExpiry = TimeSpan.FromMinutes(60);
    public const int BatchSize = 20;
    public const string WorkerLostError = "EXPLORE_WORKER_LOST: no report from the explore worker for 10 minutes.";
    public const string NoWorkerError = "EXPLORE_NO_WORKER: no explore worker took the job within 60 minutes.";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException or TimeoutException or HttpRequestException)
            {
                LogFailed(logger, ex.GetType().Name);
            }
        }
    }

    /// <summary>One pass; returns (jobs dispatched, jobs failed: expired in the queue or lost while running).</summary>
    public async Task<(int Dispatched, int Failed)> RunOnceAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var failed = 0;
        foreach (var (jobId, tenantId) in await store.ExpiredQueuedAsync(now - QueuedExpiry, BatchSize, ct).ConfigureAwait(false))
        {
            failed += await FailAsync(jobId, tenantId, NoWorkerError, ct).ConfigureAwait(false) ? 1 : 0;
        }

        var dispatched = 0;
        if (dispatcher is not PendingExploreDispatcher)
        {
            foreach (var job in await store.QueuedAsync(now - RetryAfter, BatchSize, ct).ConfigureAwait(false))
            {
                dispatched += await dispatcher.DispatchAsync(job, ct).ConfigureAwait(false) ? 1 : 0;
            }
        }

        foreach (var (jobId, tenantId) in await store.StaleRunningAsync(now - StaleAfter, BatchSize, ct).ConfigureAwait(false))
        {
            failed += await FailAsync(jobId, tenantId, WorkerLostError, ct).ConfigureAwait(false) ? 1 : 0;
        }

        return (dispatched, failed);
    }

    private async Task<bool> FailAsync(Guid jobId, Guid tenantId, string error, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Set(tenantId);
        var recorder = scope.ServiceProvider.GetRequiredService<JobProgressRecorder>();
        if (!await recorder.RecordAsync(jobId, new JobUpdate(JobStatuses.Failed, null, null, error, null), ct).ConfigureAwait(false))
        {
            return false;
        }

        LogFailedJob(logger, jobId, error[..error.IndexOf(':', StringComparison.Ordinal)]);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} failed by the dispatch sweep ({Code}).")]
    private static partial void LogFailedJob(ILogger logger, Guid jobId, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Explore dispatch pass failed ({Error}); retrying next pass.")]
    private static partial void LogFailed(ILogger logger, string error);
}
