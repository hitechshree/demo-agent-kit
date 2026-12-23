namespace DemoAgent.Shared.Egress;

/// <summary>Local/dev/test without Redis: no egress proxy runs, so there is nothing to write.</summary>
public sealed class NoEgressAllowlistStore : IEgressAllowlistStore
{
    public Task GrantSessionAsync(Guid sessionId, Guid appId, IReadOnlyList<string> urlAllowlist, string proxyToken, int maxMinutes,
        CancellationToken ct) => Task.CompletedTask;

    public Task RevokeSessionAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;

    public Task PublishAppAsync(Guid appId, IReadOnlyList<string> urlAllowlist, CancellationToken ct) => Task.CompletedTask;
}
