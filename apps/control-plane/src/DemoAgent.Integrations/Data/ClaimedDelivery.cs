namespace DemoAgent.Integrations.Data;

/// <summary>A due webhook delivery leased to this instance: only ids cross tenants.</summary>
public sealed record ClaimedDelivery(Guid TenantId, Guid Id);
