using System.Text.Json;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record MapPageDto(
    string PageKey, string UrlPattern, string Title, string Purpose, JsonElement? ReachSteps, JsonElement? KeyElements,
    string? ScreenshotRef);

internal sealed record FeatureDto(
    string Name, string Description, string[]? TalkingPoints, string[] PageKeys, string[]? Audiences, int? Priority);

internal sealed record ForbiddenRuleDto(Guid Id, string Kind, JsonElement Pattern, string Reason, bool Enabled);

/// <summary>Body of PUT .../maps/{version} and of import (the export format minus server-owned fields).</summary>
internal sealed record MapRequest(string? Notes, MapPageDto[] Pages, FeatureDto[] Features);

internal sealed record MapSummary(
    Guid Id, int Version, string Status, string Source, string? Notes, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt);

/// <summary>The full map (03-api.md section 4.2); also the export and import format.</summary>
internal sealed record MapResponse(
    Guid Id, Guid AppId, int Version, string Status, string Source, string? Notes, DateTimeOffset CreatedAt,
    DateTimeOffset? PublishedAt, IReadOnlyList<MapPageDto> Pages, IReadOnlyList<FeatureDto> Features,
    IReadOnlyList<ForbiddenRuleDto> ForbiddenRules);
