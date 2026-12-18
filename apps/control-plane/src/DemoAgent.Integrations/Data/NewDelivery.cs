namespace DemoAgent.Integrations.Data;

/// <summary>A delivery to record before the first attempt.</summary>
public sealed record NewDelivery(
    Guid IntegrationId, string Kind, string EventType, Guid EventId, Guid? SessionId, string? PayloadJson, DateTimeOffset? NextAttemptAt);
