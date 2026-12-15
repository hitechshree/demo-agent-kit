using DemoAgent.Orchestrator.Pool;
using DemoAgent.Orchestrator.Sessions;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Options;

namespace DemoAgent.Orchestrator.Messaging;

/// <summary>
/// SessionCompleted (queue <c>session.completed.orchestrator</c>): records the end of a session the Orchestrator
/// assigned (its tenant must match the assignment) and drops the assignment. The worker exits after sending it and its
/// container is replaced (compose <c>restart: always</c>, Kubernetes later), so a worker never serves a second
/// session (hard rule 6). A completion for a session without an assignment is ignored: the sweeper fails such a
/// session when its worker's heartbeat is gone.
/// </summary>
public sealed partial class SessionCompletedHandler(ISessionStore sessions, IWorkerPool pool, IOptions<OrchestratorOptions> options,
    ILogger<SessionCompletedHandler> logger) : IMessageHandler<SessionCompleted>
{
    public async Task HandleAsync(SessionCompleted message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var region = options.Value.Region;
        var assignment = await pool.AssignmentAsync(region, message.SessionId, ct).ConfigureAwait(false);
        if (assignment is null || assignment.TenantId != message.TenantId)
        {
            LogUnknown(message.SessionId);
            return;
        }

        var changed = await sessions.CompleteAsync(message, assignment.WorkerId, ct).ConfigureAwait(false);
        await pool.RemoveAssignmentAsync(region, message.SessionId, ct).ConfigureAwait(false);
        var reason = ContractEnums.Wire(message.EndReason);
        LogCompleted(message.SessionId, reason, changed);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Session {SessionId} ended ({EndReason}); recorded: {Changed}")]
    private partial void LogCompleted(Guid sessionId, string endReason, bool changed);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignored SessionCompleted for {SessionId}: no matching assignment")]
    private partial void LogUnknown(Guid sessionId);
}
