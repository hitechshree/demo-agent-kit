namespace DemoAgent.Core.Api.Retention;

/// <summary>Cross-tenant data access of the retention job (BYPASSRLS ops role; every query filters by tenant_id).</summary>
public interface IRetentionStore
{
    Task<IReadOnlyList<TenantRetention>> ListTenantsAsync(CancellationToken ct);

    /// <summary>Up to <paramref name="limit"/> sessions of the tenant requested before <paramref name="cutoff"/>, oldest first.</summary>
    Task<IReadOnlyList<ExpiredSession>> ListExpiredSessionsAsync(Guid tenantId, DateTimeOffset cutoff, int limit, CancellationToken ct);

    /// <summary>
    /// Deletes the sessions with their briefs, events, webhook deliveries, meeting bots and participants in one statement and writes one
    /// audit_log entry.
    /// </summary>
    Task<int> DeleteSessionsAsync(Guid tenantId, IReadOnlyList<Guid> sessionIds, int artefacts, CancellationToken ct);

    /// <summary>Deletes up to <paramref name="limit"/> visitors without sessions last seen before the cutoff (audited).</summary>
    Task<int> DeleteOrphanVisitorsAsync(Guid tenantId, DateTimeOffset cutoff, int limit, CancellationToken ct);

    /// <summary>Which of <paramref name="sessionIds"/> still exist for the tenant.</summary>
    Task<IReadOnlySet<Guid>> ExistingSessionsAsync(Guid tenantId, IReadOnlyCollection<Guid> sessionIds, CancellationToken ct);

    /// <summary>One audit_log entry <c>retention.orphan_artefacts_purged</c> with the counts.</summary>
    Task AuditOrphanArtefactsAsync(Guid tenantId, int sessions, int artefacts, CancellationToken ct);

    /// <summary>Nulls meeting_url_enc of bots that left at or before <paramref name="leftBefore"/>; audited per tenant.</summary>
    Task<int> PurgeMeetingUrlsAsync(DateTimeOffset leftBefore, CancellationToken ct);

    /// <summary>Deletes OAuth install states (all tenants) that expired before <paramref name="now"/>.</summary>
    Task<int> DeleteExpiredOAuthStatesAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>Drops the monthly session_events partitions that end at or before <paramref name="olderThan"/>; returns their names.</summary>
    Task<IReadOnlyList<string>> DropSessionEventPartitionsAsync(DateTimeOffset olderThan, CancellationToken ct);
}
