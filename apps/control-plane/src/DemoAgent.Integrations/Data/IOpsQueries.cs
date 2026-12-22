namespace DemoAgent.Integrations.Data;

/// <summary>
/// The only cross-tenant queries of the service (ops role, BYPASSRLS; ADR 0026). Both return ids, never content:
/// everything else runs under the tenant they return.
/// </summary>
public interface IOpsQueries
{
    /// <summary>Deletes the pending install with this state hash and returns it, or null when unknown or expired.</summary>
    Task<ConsumedOAuthState?> ConsumeOAuthStateAsync(string type, string stateHash, CancellationToken ct);

    /// <summary>Leases up to <paramref name="limit"/> due webhook deliveries for <paramref name="lease"/>.</summary>
    Task<IReadOnlyList<ClaimedDelivery>> ClaimDueWebhooksAsync(int limit, TimeSpan lease, CancellationToken ct);
}
