using DemoAgent.Orchestrator.Pool;
using DemoAgent.Orchestrator.Sessions;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Options;

namespace DemoAgent.Orchestrator.Messaging;

/// <summary>
/// WorkerHeartbeat (queue <c>worker.heartbeat</c>): a busy worker reporting its session moves that session from
/// assigned to live, but only when the Orchestrator assigned that session to that worker. The heartbeat key itself is
/// refreshed by the worker in Redis (04-worker.md section 1).
/// </summary>
public sealed partial class HeartbeatHandler(ISessionStore sessions, IWorkerPool pool, IOptions<OrchestratorOptions> options,
    ILogger<HeartbeatHandler> logger, OrchestratorMetrics? metrics = null) : IMessageHandler<WorkerHeartbeat>
{
    public async Task HandleAsync(WorkerHeartbeat message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        // The region label is ours, not the worker's: one Orchestrator serves one region.
        metrics?.RecordWorkerLoad(options.Value.Region, ContractEnums.Wire(message.State), message.CpuPct, message.MemMb);
        if (message.State != WorkerHeartbeatState.Busy || message.SessionId is not { } sessionId)
        {
            return;
        }

        var assignment = await pool.AssignmentAsync(options.Value.Region, sessionId, ct).ConfigureAwait(false);
        if (assignment is null || !string.Equals(assignment.WorkerId, message.WorkerId, StringComparison.Ordinal))
        {
            return;
        }

        if (await sessions.MarkLiveAsync(sessionId, assignment.WorkerId, ct).ConfigureAwait(false))
        {
            LogLive(sessionId, assignment.WorkerId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Session {SessionId} is live on worker {WorkerId}")]
    private partial void LogLive(Guid sessionId, string workerId);
}
