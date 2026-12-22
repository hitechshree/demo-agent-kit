using System.Text.Json.Serialization;

namespace DemoAgent.Orchestrator.Explore;

/// <summary>Core.Api -> Orchestrator: hand a queued explore or replay job to an explore worker (ADR 0043).</summary>
public sealed record ExploreAssignRequest(
    [property: JsonPropertyName("job_id")] Guid JobId,
    [property: JsonPropertyName("tenant_id")] Guid TenantId,
    [property: JsonPropertyName("app_id")] Guid AppId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("region")] string Region)
{
    /// <summary>The problem with the request, or null when it is valid for <paramref name="region"/>.</summary>
    public static string? Problem(ExploreAssignRequest? request, string region) => request switch
    {
        null => "A request body is required.",
        { JobId: var j, TenantId: var t, AppId: var a } when j == Guid.Empty || t == Guid.Empty || a == Guid.Empty =>
            "job_id, tenant_id and app_id are required.",
        _ when !string.Equals(request.Region, region, StringComparison.Ordinal) => "This Orchestrator serves another region.",
        _ when ParseKind(request.Kind) is null => "kind must be explore or playbook_replay.",
        _ => null,
    };

    public static DemoAgent.Shared.Contracts.AssignExploreKind? ParseKind(string? kind) => kind switch
    {
        "explore" => DemoAgent.Shared.Contracts.AssignExploreKind.Explore,
        "playbook_replay" => DemoAgent.Shared.Contracts.AssignExploreKind.Playbook_replay,
        _ => null,
    };
}
