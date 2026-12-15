namespace DemoAgent.Gateway.Routing;

/// <summary>
/// Path checks shared by the middlewares. Routing matches <c>/v1/sessions/</c> and any casing to the sessions route,
/// so every check that guards that route must match the same way (a stricter check would be skipped by a slash).
/// </summary>
public static class GatewayPaths
{
    public const string Sessions = "/v1/sessions";
    public const string Hooks = "/v1/hooks";

    /// <summary>Largest request body for anonymous session creation.</summary>
    public const long MaxSessionBodyBytes = 64 * 1024;

    /// <summary>Largest inbound webhook body.</summary>
    public const long MaxHookBodyBytes = 1024 * 1024;

    public static bool IsSessions(PathString path) =>
        string.Equals(path.Value?.TrimEnd('/'), Sessions, StringComparison.OrdinalIgnoreCase);

    public static bool IsHook(PathString path) => path.StartsWithSegments(Hooks, StringComparison.OrdinalIgnoreCase);

    /// <summary>Body limit for the anonymous entry points, or null to keep the server default.</summary>
    public static long? MaxBodyBytes(PathString path) =>
        IsSessions(path) ? MaxSessionBodyBytes : IsHook(path) ? MaxHookBodyBytes : null;
}
