using System.Text.Json;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>A screen type in a product map, keyed like reports.sales (core.map_pages).</summary>
public sealed class MapPage
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid MapId { get; init; }
    public required string PageKey { get; init; }
    public required string UrlPattern { get; init; }
    public required string Title { get; init; }
    public required string Purpose { get; init; }
    public JsonDocument ReachSteps { get; init; } = JsonDocument.Parse("[]");
    public JsonDocument KeyElements { get; init; } = JsonDocument.Parse("[]");
    public string? ScreenshotRef { get; init; }
}
