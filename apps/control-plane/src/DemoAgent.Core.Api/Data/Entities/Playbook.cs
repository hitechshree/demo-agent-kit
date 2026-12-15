using System.Text.Json;
using Pgvector;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>A recorded deterministic demo path (core.playbooks).</summary>
public sealed class Playbook
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid AppId { get; init; }
    /// <summary>Stable key within the app (e.g. <c>invoice.create</c>); imports update the playbook with the same key.</summary>
    public string? Key { get; init; }
    public required string Intent { get; init; }
    public required string[] TriggerPhrases { get; init; }
    public Vector? IntentEmbedding { get; init; }
    public required JsonDocument Steps { get; init; }
    public JsonDocument? ParamsSchema { get; init; }
    public required JsonDocument SuccessCheck { get; init; }
    public string Status { get; init; } = "draft";
    public int Version { get; init; } = 1;
    public int Runs { get; init; }
    public int Successes { get; init; }
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}
