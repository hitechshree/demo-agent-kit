using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>Post-session sales summary (core.briefs).</summary>
public sealed class Brief
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid SessionId { get; init; }
    public required JsonDocument Body { get; init; }
    public required string LeadScore { get; init; }
    public required string Model { get; init; }
    public required string PromptVersion { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string CrmSyncStatus { get; init; } = "pending";
    public JsonDocument? CrmSyncDetail { get; init; }
}
