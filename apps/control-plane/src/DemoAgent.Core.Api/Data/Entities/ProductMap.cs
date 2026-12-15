using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>A versioned product map of a target app (core.product_maps). At most one published per app.</summary>
public sealed class ProductMap
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid AppId { get; init; }
    public required int Version { get; init; }
    public required string Status { get; init; }
    public required string Source { get; init; }
    public string? Notes { get; init; }
    public Guid? CreatedBy { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>One-paragraph description of the app for the agent's prompt (import format, ADR 0021).</summary>
    public string? AppSummary { get; init; }

    /// <summary>Glob patterns of the app's login pages; the worker signs in when it lands on one.</summary>
    public string[] LoginUrlGlobs { get; init; } = [];

    /// <summary>Accessible name of an element present on the home page after sign-in.</summary>
    public string? HomeMarker { get; init; }

    /// <summary>Named sample values (string to string object) the agent may type into forms.</summary>
    public JsonDocument SampleData { get; init; } = JsonDocument.Parse("{}");
}
