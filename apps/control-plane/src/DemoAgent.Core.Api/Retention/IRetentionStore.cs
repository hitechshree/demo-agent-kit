namespace DemoAgent.Core.Api.Retention;

/// <summary>Cross-tenant data access of the retention job (BYPASSRLS ops role; every query filters by tenant_id).</summary>
public interface IRetentionStore
{
    Task<IReadOnlyList<TenantRetention>> ListTenantsAsync(CancellationToken ct);

    /// <summary>Up to <paramref name="limit"/> sessions of the tenant requested before <paramref name="cutoff"/>, oldest first.</summary>
    Task<IReadOnlyList<ExpiredSession>> ListExpiredSessionsAsync(Guid tenantId, DateTimeOffset cutoff, int limit, CancellationToken ct);

    /// <summary>Deletes the sessions with their briefs and events in one transaction and writes one audit_log entry.</summary>
    Task<int> DeleteSessionsAsync(Guid tenantId, IReadOnlyList<Guid> sessionIds, int artefacts, CancellationToken ct);
}
