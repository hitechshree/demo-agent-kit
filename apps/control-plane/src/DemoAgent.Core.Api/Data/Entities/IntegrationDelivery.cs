using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>One CRM sync or outbound webhook delivery (core.integration_deliveries, the delivery log).</summary>
public sealed class IntegrationDelivery
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid IntegrationId { get; init; }
    public required string Kind { get; init; }
    public required string EventType { get; init; }
    public required Guid EventId { get; init; }
    public Guid? SessionId { get; init; }
    public JsonDocument? Payload { get; init; }
    public string Status { get; init; } = "pending";
    public int Attempts { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public DateTimeOffset? LockedUntil { get; init; }
    public int? LastStatusCode { get; init; }
    public string? LastError { get; init; }
    public string? ExternalId { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; init; }
}
