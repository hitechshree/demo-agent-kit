using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>Something the agent must never do in a target app (core.forbidden_rules).</summary>
public sealed class ForbiddenRule
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid AppId { get; init; }
    public required string Kind { get; init; }
    public required JsonDocument Pattern { get; init; }
    public required string Reason { get; init; }
    public bool Enabled { get; init; } = true;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
