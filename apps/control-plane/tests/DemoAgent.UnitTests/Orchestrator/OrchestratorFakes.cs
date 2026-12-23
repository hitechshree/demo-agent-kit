extern alias orchestrator;

using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Egress;
using DemoAgent.Shared.Messaging;
using orchestrator::DemoAgent.Orchestrator.Pool;
using orchestrator::DemoAgent.Orchestrator.Sessions;

namespace DemoAgent.UnitTests.Orchestrator;

internal sealed class FakePool : IWorkerPool
{
    public Queue<string> Ready { get; } = new();

    public HashSet<string> Alive { get; } = new(StringComparer.Ordinal);

    public Dictionary<Guid, WorkerAssignmentRecord> Assignments { get; } = [];

    public int StaleToRemove { get; set; }

    public Task<string?> TakeReadyAsync(string region, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Ready.TryDequeue(out var id) ? id : null);
    }

    public Task<long> ReadyCountAsync(string region, CancellationToken ct) => Task.FromResult((long)Ready.Count);

    public Task RecordAssignmentAsync(string region, WorkerAssignmentRecord assignment, CancellationToken ct)
    {
        if (FailRecord)
        {
            throw new TimeoutException("redis");
        }

        Assignments[assignment.SessionId] = assignment;
        return Task.CompletedTask;
    }

    public Task<WorkerAssignmentRecord?> AssignmentAsync(string region, Guid sessionId, CancellationToken ct) =>
        Task.FromResult(Assignments.GetValueOrDefault(sessionId));

    public bool FailRecord { get; set; }

    public Task<IReadOnlyList<WorkerAssignmentRecord>> AssignmentsAsync(string region, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WorkerAssignmentRecord>>([.. Assignments.Values]);

    public Task RemoveAssignmentAsync(string region, Guid sessionId, CancellationToken ct)
    {
        Assignments.Remove(sessionId);
        return Task.CompletedTask;
    }

    public Task<int> RemoveStaleReadyAsync(string region, CancellationToken ct) => Task.FromResult(StaleToRemove);

    public Task<bool> IsAliveAsync(string workerId, CancellationToken ct) => Task.FromResult(Alive.Contains(workerId));
}

internal sealed class FakeEgressStore : IEgressAllowlistStore
{
    public Dictionary<Guid, (Guid AppId, IReadOnlyList<string> Allowlist, string TokenSha256, int MaxMinutes)> Sessions { get; } = [];

    public List<Guid> Revoked { get; } = [];

    public bool Fail { get; set; }

    public bool FailRevoke { get; set; }

    public Task GrantSessionAsync(Guid sessionId, Guid appId, IReadOnlyList<string> urlAllowlist, string proxyToken, int maxMinutes,
        CancellationToken ct)
    {
        if (Fail)
        {
            throw new StackExchange.Redis.RedisException("down");
        }

        Sessions[sessionId] = (appId, urlAllowlist, EgressKeys.TokenSha256(proxyToken), maxMinutes);
        return Task.CompletedTask;
    }

    public Task RevokeSessionAsync(Guid sessionId, CancellationToken ct)
    {
        if (FailRevoke)
        {
            throw new TimeoutException("redis");
        }

        Revoked.Add(sessionId);
        Sessions.Remove(sessionId);
        return Task.CompletedTask;
    }

    public Task PublishAppAsync(Guid appId, IReadOnlyList<string> urlAllowlist, CancellationToken ct) => Task.CompletedTask;
}

internal sealed class FakePublisher : IMessagePublisher
{
    public List<(string Exchange, string RoutingKey, object Message, bool Mandatory, TimeSpan? Expiration)> Sent { get; } = [];

    public HashSet<string> Unroutable { get; } = new(StringComparer.Ordinal);

    public bool Throw { get; set; }

    public Task<bool> PublishAsync<T>(string exchange, string routingKey, T message, bool mandatory, TimeSpan? expiration, CancellationToken ct)
    {
        if (Throw)
        {
            throw new TimeoutException("broker did not confirm");
        }

        if (Unroutable.Contains(routingKey))
        {
            return Task.FromResult(false);
        }

        Sent.Add((exchange, routingKey, message!, mandatory, expiration));
        return Task.FromResult(true);
    }
}

internal sealed class FakeSessionStore : ISessionStore
{
    public List<(Guid Session, string Worker)> Live { get; } = [];

    public List<(SessionCompleted Message, string Worker)> Completed { get; } = [];

    public List<(Guid Session, Guid Tenant, string Worker, string Reason)> Failed { get; } = [];

    public Task<bool> MarkLiveAsync(Guid sessionId, string workerId, CancellationToken ct)
    {
        Live.Add((sessionId, workerId));
        return Task.FromResult(true);
    }

    public Task<bool> CompleteAsync(SessionCompleted completed, string workerId, CancellationToken ct)
    {
        Completed.Add((completed, workerId));
        return Task.FromResult(true);
    }

    public Task<bool> FailAsync(Guid sessionId, Guid tenantId, string workerId, string endReason, CancellationToken ct)
    {
        Failed.Add((sessionId, tenantId, workerId, endReason));
        return Task.FromResult(true);
    }
}

internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}
