namespace DemoAgent.Orchestrator.Pool;

/// <summary>A session handed to a worker, kept until the session completes or the worker's heartbeat is lost.</summary>
public sealed record WorkerAssignmentRecord(Guid SessionId, Guid TenantId, string WorkerId, DateTimeOffset AssignedAt);
