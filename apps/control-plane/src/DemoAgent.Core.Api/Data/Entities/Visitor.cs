using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>A buyer who watched a demo (core.visitors). Personal data: masked in logs (hard rule 12).</summary>
public sealed class Visitor
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public string? Email { get; init; }
    public string? Name { get; init; }
    public string? Company { get; init; }
    public string? Role { get; init; }
    public string? Phone { get; init; }
    public JsonDocument Enrichment { get; init; } = JsonDocument.Parse("{}");
    public DateTimeOffset FirstSeenAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; init; } = DateTimeOffset.UtcNow;
}
