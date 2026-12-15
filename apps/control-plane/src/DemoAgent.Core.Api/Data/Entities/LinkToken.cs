using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>A personal demo link (core.link_tokens). Only the SHA-256 of the token is stored.</summary>
public sealed class LinkToken
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid AppId { get; init; }
    public required string TokenHash { get; init; }
    public JsonDocument Prefill { get; init; } = JsonDocument.Parse("{}");
    public Guid? CreatedBy { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public int MaxUses { get; init; } = 5;
    public int Uses { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
