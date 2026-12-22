namespace DemoAgent.PostProcessing.Sessions;

/// <summary>PostProcessing's database access. Every call runs under <paramref name="tenantId"/> (RLS).</summary>
public interface ISessionDataStore
{
    /// <summary>The session with its tenant, app, persona, visitor and events; null when the tenant has no such session.</summary>
    Task<SessionContext?> LoadAsync(Guid tenantId, Guid sessionId, CancellationToken ct);

    /// <summary>The brief already stored for the session, if any (redelivered SessionCompleted).</summary>
    Task<StoredBrief?> FindBriefAsync(Guid tenantId, Guid sessionId, CancellationToken ct);

    /// <summary>Inserts the brief; false when the session already has one.</summary>
    Task<bool> InsertBriefAsync(Guid tenantId, StoredBrief brief, CancellationToken ct);

    Task<DeliveryTargets> DeliveryTargetsAsync(Guid tenantId, CancellationToken ct);
}
