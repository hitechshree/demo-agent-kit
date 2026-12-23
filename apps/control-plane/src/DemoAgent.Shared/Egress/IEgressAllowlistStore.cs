namespace DemoAgent.Shared.Egress;

/// <summary>Writes the per-session and per-app egress grants the proxy helper reads (ADR 0044).</summary>
public interface IEgressAllowlistStore
{
    /// <summary>Grants a session: token hash, app id and the app's allowlist snapshot, with a TTL of the session's max minutes + margin.</summary>
    Task GrantSessionAsync(Guid sessionId, Guid appId, IReadOnlyList<string> urlAllowlist, string proxyToken, int maxMinutes,
        CancellationToken ct);

    /// <summary>Drops a session's grant (session ended or failed). Idempotent.</summary>
    Task RevokeSessionAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Publishes an app's current allowlist; live sessions of the app see it on the proxy's next check.</summary>
    Task PublishAppAsync(Guid appId, IReadOnlyList<string> urlAllowlist, CancellationToken ct);
}
