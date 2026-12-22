using System.Text.Json.Nodes;

namespace DemoAgent.Integrations.Data;

/// <summary>Tenant-scoped reads and writes as the app role (RLS): every call names its tenant.</summary>
public interface IIntegrationStore
{
    /// <summary>Connected integrations of the tenant, oldest first.</summary>
    Task<IReadOnlyList<IntegrationRecord>> ConnectedAsync(Guid tenantId, CancellationToken ct);

    Task<IntegrationRecord?> FindAsync(Guid tenantId, Guid integrationId, CancellationToken ct);

    /// <summary>Creates the tenant's connection of a CRM type or reconnects the existing one (status connected).</summary>
    Task<IntegrationRecord> UpsertCrmAsync(Guid tenantId, string type, JsonObject config, string secretRef, CancellationToken ct);

    Task UpdateIntegrationAsync(Guid tenantId, Guid integrationId, JsonObject config, string status, string? lastError,
        CancellationToken ct);

    Task<LeadSource?> LeadAsync(Guid tenantId, Guid briefId, CancellationToken ct);

    /// <summary>Records a delivery, or returns the existing one for the same integration and event (idempotency).</summary>
    Task<(DeliveryRecord Delivery, bool Created)> StartDeliveryAsync(Guid tenantId, NewDelivery delivery, CancellationToken ct);

    Task<DeliveryRecord?> LoadDeliveryAsync(Guid tenantId, Guid deliveryId, CancellationToken ct);

    Task FinishAttemptAsync(Guid tenantId, Guid deliveryId, DeliveryResult result, CancellationToken ct);

    /// <summary>core.briefs.crm_sync_status (pending, synced, failed, skipped) and its detail JSON.</summary>
    Task SetBriefSyncAsync(Guid tenantId, Guid briefId, string status, JsonObject detail, CancellationToken ct);
}
