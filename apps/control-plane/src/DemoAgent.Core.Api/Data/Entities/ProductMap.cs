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
}
