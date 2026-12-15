namespace DemoAgent.Orchestrator.Pool;

/// <summary>The warm-worker pool and the live assignments of one region.</summary>
public interface IWorkerPool
{
    /// <summary>Takes one ready worker whose heartbeat is current, or null when none is ready.</summary>
    Task<string?> TakeReadyAsync(string region, CancellationToken ct);

    Task<long> ReadyCountAsync(string region, CancellationToken ct);

    Task RecordAssignmentAsync(string region, WorkerAssignmentRecord assignment, CancellationToken ct);

    /// <summary>The assignment of one session, or null when the Orchestrator did not hand it out (or it has ended).</summary>
    Task<WorkerAssignmentRecord?> AssignmentAsync(string region, Guid sessionId, CancellationToken ct);

    Task<IReadOnlyList<WorkerAssignmentRecord>> AssignmentsAsync(string region, CancellationToken ct);

    Task RemoveAssignmentAsync(string region, Guid sessionId, CancellationToken ct);

    /// <summary>Removes ready-set members whose heartbeat key has expired; returns how many.</summary>
    Task<int> RemoveStaleReadyAsync(string region, CancellationToken ct);

    /// <summary>Whether the worker's heartbeat key (<c>worker:&lt;id&gt;</c>, TTL 15 s) still exists.</summary>
    Task<bool> IsAliveAsync(string workerId, CancellationToken ct);
}
