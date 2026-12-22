using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>One live demo conversation (core.sessions).</summary>
public sealed class Session
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid AppId { get; init; }
    public required Guid PersonaId { get; init; }
    public required Guid MapVersionId { get; init; }
    public Guid? VisitorId { get; init; }
    public required string Channel { get; init; }
    public Guid? LinkTokenId { get; init; }
    public required string Status { get; init; }
    public string Language { get; init; } = "en";
    public string[] LanguagesUsed { get; init; } = [];
    public string? WorkerId { get; init; }
    public required string Region { get; init; }
    public string? PromptVersion { get; init; }
    public DateTimeOffset RequestedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public string? EndReason { get; init; }
    public int? DurationS { get; init; }
    public string? RecordingRef { get; init; }
    public string? TranscriptRef { get; init; }
    public string? ActionLogRef { get; init; }
    public JsonDocument? Usage { get; init; }
    public decimal? CostUsd { get; init; }
    public string? ClientIpHash { get; init; }
    public string? UserAgent { get; init; }

    /// <summary>When PostProcessing added the session to core.usage_monthly (once per session, ADR 0027).</summary>
    public DateTimeOffset? MeteredAt { get; init; }
}
