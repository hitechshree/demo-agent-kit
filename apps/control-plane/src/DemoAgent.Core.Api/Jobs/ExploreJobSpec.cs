using System.Text.Json;
using DemoAgent.Core.Api.Maps;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// What an explore worker reads with its job token (<c>GET /internal/v1/worker/explore-job</c>, ADR 0043): the shape of
/// the worker's <c>ExploreJob</c> (apps/worker/demo_agent/explore/run.py). Never a credential, only its reference
/// (hard rule 4). The published map is the import format of ADR 0021 with only published playbooks.
/// </summary>
internal sealed record ExploreJobSpec(
    Guid JobId, Guid TenantId, Guid AppId, string Kind, ExploreAppSpec App, string? CredentialRef,
    IReadOnlyList<ExploreRuleSpec> ForbiddenRules, MapImportDocument? PublishedMap, int MaxPages, int MaxMinutes)
{
    public const int DefaultMaxPages = 300;
    public const int DefaultMaxMinutes = 120;
}

internal sealed record ExploreAppSpec(
    string Name, string BaseUrl, IReadOnlyList<string> UrlAllowlist, IReadOnlyList<string> LoginUrlGlobs, string HomeMarker,
    int ViewportWidth, int ViewportHeight);

internal sealed record ExploreRuleSpec(string Kind, JsonElement Pattern, bool Enabled);

/// <summary>The draft map version created from an explorer run.</summary>
internal sealed record ExploreDraftCreated(Guid MapId, int Version);
