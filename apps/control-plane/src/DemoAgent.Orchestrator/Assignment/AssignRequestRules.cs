using DemoAgent.Shared.Contracts;

namespace DemoAgent.Orchestrator.Assignment;

/// <summary>Checks an <see cref="AssignRequest"/> before any worker is taken, so a bad request never costs a worker.</summary>
public static class AssignRequestRules
{
    public const int MaxText = 200;
    public const int MaxCredentialRef = 500;
    public const int MaxFeatureFlags = 50;
    public const int MaxAllowlist = 50;
    public const int MaxAllowlistEntry = 500;

    /// <summary>The problem with the request, or null when it is valid for <paramref name="region"/>.</summary>
    public static string? Problem(AssignRequest? request, string region)
    {
        if (request is null)
        {
            return "A request body is required.";
        }

        return request switch
        {
            { SessionId: var s, TenantId: var t, AppId: var a, MapVersionId: var m, PersonaId: var p }
                when s == Guid.Empty || t == Guid.Empty || a == Guid.Empty || m == Guid.Empty || p == Guid.Empty =>
                "session_id, tenant_id, app_id, map_version_id and persona_id are required.",
            _ when !string.Equals(request.Region, region, StringComparison.Ordinal) => "This Orchestrator serves another region.",
            _ when ParseChannel(request.Channel) is null => "Unknown channel.",
            _ when request.MaxMinutes is < 1 or > 240 => "max_minutes must be between 1 and 240.",
            _ when string.IsNullOrWhiteSpace(request.CredentialRef) || request.CredentialRef.Length > MaxCredentialRef =>
                "credential_ref is required.",
            _ when string.IsNullOrWhiteSpace(request.Language) || request.Language.Length > 16 => "language is required.",
            _ when request.Visitor is null => "visitor is required.",
            _ when TooLong(request.Visitor.Name) || TooLong(request.Visitor.Email) || TooLong(request.Visitor.Company) =>
                "Visitor fields are too long.",
            _ when request.FeatureFlags is { Count: > MaxFeatureFlags } flags || request.FeatureFlags?.Keys.Any(TooLong) == true =>
                "Too many feature flags.",
            _ when request.UrlAllowlist is { } globs
                && (globs.Count > MaxAllowlist || globs.Any(g => string.IsNullOrWhiteSpace(g) || g.Length > MaxAllowlistEntry)) =>
                "url_allowlist has too many or invalid entries.",
            _ when request.UrlAllowlist is { } hostGlobs && !hostGlobs.All(AllowlistHostRule.IsAllowed) =>
                "url_allowlist has a host wildcard broader than one label under a registrable domain.",
            _ => null,
        };
    }

    public static SessionChannel? ParseChannel(string? channel) => channel switch
    {
        "widget" => SessionChannel.Widget,
        "link" => SessionChannel.Link,
        "meeting" => SessionChannel.Meeting,
        _ => null,
    };

    private static bool TooLong(string? value) => value is { Length: > MaxText };
}
