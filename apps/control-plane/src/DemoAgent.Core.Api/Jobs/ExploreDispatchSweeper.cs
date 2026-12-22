using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Tenancy;
using Npgsql;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Keeps explore jobs moving (ADR 0043), every <see cref="Interval"/> while the Orchestrator dispatcher is configured:
/// offers queued jobs again (none was ready, or the Orchestrator was down), and fails running jobs whose worker sent
/// nothing for <see cref="StaleAfter"/> (the worker died; it reports at least every 30 s), which also raises the
/// "job failed" alert through the recorder.
/// </summary>
public sealed partial class ExploreDispatchSweeper(JobDispatchStore store, IExploreDispatcher dispatcher, IServiceScopeFactory scopes,
    TimeProvider clock, ILogger<ExploreDispatchSweeper> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(10);
    public const int BatchSize = 20;
    public const string WorkerLostError = "EXPLORE_WORKER_LOST: no report from the explore worker for 10 minutes.";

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

    /// <summary>One pass; returns (jobs dispatched, jobs failed as lost).</summary>
    public async Task<(int Dispatched, int Lost)> RunOnceAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var dispatched = 0;
        foreach (var job in await store.QueuedAsync(now - RetryAfter, BatchSize, ct).ConfigureAwait(false))
        {
            if (await dispatcher.DispatchAsync(job, ct).ConfigureAwait(false))
            {
                dispatched++;
            }
        }

        var lost = 0;
        foreach (var (jobId, tenantId) in await store.StaleRunningAsync(now - StaleAfter, BatchSize, ct).ConfigureAwait(false))
        {
            await using var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<TenantContext>().Set(tenantId);
            var recorder = scope.ServiceProvider.GetRequiredService<JobProgressRecorder>();
            if (await recorder.RecordAsync(jobId, new JobUpdate(JobStatuses.Failed, null, null, WorkerLostError, null), ct)
                    .ConfigureAwait(false))
            {
                lost++;
                LogLost(logger, jobId);
            }
        }

        return (dispatched, lost);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {JobId} failed: its explore worker stopped reporting.")]
    private static partial void LogLost(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Explore dispatch pass failed ({Error}); retrying next pass.")]
    private static partial void LogFailed(ILogger logger, string error);
}
