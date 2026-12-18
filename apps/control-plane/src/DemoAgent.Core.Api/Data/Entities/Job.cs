using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>A background job of a target app (core.jobs, ADR 0031): an explorer run or a playbook replay.</summary>
public sealed class Job
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid AppId { get; init; }
    public required string Kind { get; init; }
    public string Status { get; init; } = JobStatuses.Queued;
    public string Trigger { get; init; } = "manual";
    public JsonDocument Progress { get; init; } = JsonDocument.Parse("{}");
    public JsonDocument? Result { get; init; }
    public string? Error { get; init; }
    public Guid? DraftMapId { get; init; }
    public Guid? CreatedBy { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}
