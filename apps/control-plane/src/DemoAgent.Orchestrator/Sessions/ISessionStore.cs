using DemoAgent.Shared.Contracts;

namespace DemoAgent.Orchestrator.Sessions;

/// <summary>
/// Session status changes the Orchestrator owns (cross-tenant, ops role; 02-database.md section 1). Every change names
/// the worker the Orchestrator assigned, so a message about another worker's session changes nothing.
/// </summary>
public interface ISessionStore
{
    /// <summary>assigned -> live, on a busy heartbeat of the assigned worker. False when nothing changed.</summary>
    Task<bool> MarkLiveAsync(Guid sessionId, string workerId, CancellationToken ct);

    /// <summary>Records SessionCompleted (completed, or failed for worker_error). False when nothing changed.</summary>
    Task<bool> CompleteAsync(SessionCompleted completed, string workerId, CancellationToken ct);

    /// <summary>Marks an open session failed (heartbeat lost). False when it had already ended.</summary>
    Task<bool> FailAsync(Guid sessionId, Guid tenantId, string workerId, string endReason, CancellationToken ct);
}
