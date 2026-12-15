using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>The tenant's web app the agent demonstrates (core.target_apps). Holds a secret-store reference, never a secret.</summary>
public sealed class TargetApp
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required string Name { get; init; }
    public required string BaseUrl { get; init; }
    public required string[] UrlAllowlist { get; init; }
    public required string LoginMethod { get; init; }
    public required string CredentialRef { get; init; }
    public JsonDocument? LoginScript { get; init; }
    public string ResetMethod { get; init; } = "none";
    public string? ResetHookUrl { get; init; }
    public Guid? ResetPlaybookId { get; init; }
    public int ZoomPercent { get; init; } = 100;
    public int ViewportWidth { get; init; } = 1280;
    public int ViewportHeight { get; init; } = 800;
    public string Status { get; init; } = "draft";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}
