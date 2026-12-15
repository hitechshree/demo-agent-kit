using DemoAgent.Orchestrator.Sessions;
using Microsoft.Extensions.Options;

namespace DemoAgent.Orchestrator.Pool;

/// <summary>
/// Every <see cref="Interval"/>: drops ready workers whose heartbeat expired, fails sessions whose worker's heartbeat
/// was lost (end_reason worker_error) and refreshes the ready_workers gauge.
/// </summary>
public sealed partial class PoolSweeper(IWorkerPool pool, ISessionStore sessions, IOptions<OrchestratorOptions> options,
    OrchestratorMetrics metrics, TimeProvider clock, ILogger<PoolSweeper> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>A just-assigned worker gets this long before a missing heartbeat counts as lost.</summary>
    public static readonly TimeSpan AssignGrace = TimeSpan.FromSeconds(20);

    public const string HeartbeatLostReason = "worker_error";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                await SweepAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogSweepFailed(ex.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    public async Task SweepAsync(CancellationToken ct)
    {
        var region = options.Value.Region;
        var stale = await pool.RemoveStaleReadyAsync(region, ct).ConfigureAwait(false);
        if (stale > 0)
        {
            LogStale(stale, region);
        }

        foreach (var assignment in await pool.AssignmentsAsync(region, ct).ConfigureAwait(false))
        {
            try
            {
                await SweepAssignmentAsync(region, assignment, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogSweepFailed(ex.GetType().Name);
            }
        }

        metrics.SetReadyWorkers(region, await pool.ReadyCountAsync(region, ct).ConfigureAwait(false));
    }

    private async Task SweepAssignmentAsync(string region, WorkerAssignmentRecord assignment, CancellationToken ct)
    {
        if (clock.GetUtcNow() - assignment.AssignedAt < AssignGrace
            || await pool.IsAliveAsync(assignment.WorkerId, ct).ConfigureAwait(false))
        {
            return;
        }

        var failed = await sessions.FailAsync(assignment.SessionId, assignment.TenantId, assignment.WorkerId, HeartbeatLostReason, ct)
            .ConfigureAwait(false);
        await pool.RemoveAssignmentAsync(region, assignment.SessionId, ct).ConfigureAwait(false);
        LogHeartbeatLost(assignment.SessionId, assignment.WorkerId, failed);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Count} stale ready workers in {Region}")]
    private partial void LogStale(int count, string region);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Worker {WorkerId} lost its heartbeat; session {SessionId} marked failed: {Failed}")]
    private partial void LogHeartbeatLost(Guid sessionId, string workerId, bool failed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Pool sweep failed ({Error})")]
    private partial void LogSweepFailed(string error);
}
