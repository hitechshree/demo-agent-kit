namespace DemoAgent.Integrations.Data;

/// <summary>A row of core.integration_deliveries (the delivery log).</summary>
public sealed record DeliveryRecord(
    Guid Id, Guid TenantId, Guid IntegrationId, string Kind, string EventType, Guid EventId, Guid? SessionId, string? PayloadJson,
    string Status, int Attempts);
