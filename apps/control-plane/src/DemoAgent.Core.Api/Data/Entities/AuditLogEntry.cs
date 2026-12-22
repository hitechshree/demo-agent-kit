using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>An append-only record of an admin change (core.audit_log).</summary>
public sealed class AuditLogEntry
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public Guid? ActorUserId { get; init; }
    public required string Action { get; init; }
    public required string EntityType { get; init; }
    public Guid? EntityId { get; init; }
    public JsonDocument? Before { get; init; }
    public JsonDocument? After { get; init; }
    public string? IpHash { get; init; }
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
}
