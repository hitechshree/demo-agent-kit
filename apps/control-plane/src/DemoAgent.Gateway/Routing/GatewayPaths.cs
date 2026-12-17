namespace DemoAgent.Gateway.Routing;

/// <summary>
/// Path checks shared by the middlewares. Routing matches <c>/v1/sessions/</c> and any casing to the sessions route,
/// so every check that guards that route must match the same way (a stricter check would be skipped by a slash).
/// </summary>
public static class GatewayPaths
{
    public const string Sessions = "/v1/sessions";
    public const string Hooks = "/v1/hooks";

    /// <summary>Also the widget's anonymous "Join my meeting instead" when sent with a widget key (ADR 0034).</summary>
    public const string MeetingBots = "/v1/meetings/bots";

    /// <summary>Largest request body for anonymous session creation.</summary>
    public const long MaxSessionBodyBytes = 64 * 1024;

    /// <summary>Largest inbound webhook body.</summary>
    public const long MaxHookBodyBytes = 1024 * 1024;

    public static bool IsSessions(PathString path) =>
        string.Equals(path.Value?.TrimEnd('/'), Sessions, StringComparison.OrdinalIgnoreCase);

    public static bool IsMeetingBots(PathString path) =>
        string.Equals(path.Value?.TrimEnd('/'), MeetingBots, StringComparison.OrdinalIgnoreCase);

    /// <summary>The anonymous widget entry points: session creation and the widget's meeting join.</summary>
    public static bool IsWidgetEntry(PathString path) => IsSessions(path) || IsMeetingBots(path);

    public static bool IsHook(PathString path) => path.StartsWithSegments(Hooks, StringComparison.OrdinalIgnoreCase);

    /// <summary>Body limit for the anonymous entry points, or null to keep the server default.</summary>
    public static long? MaxBodyBytes(PathString path) =>
        IsWidgetEntry(path) ? MaxSessionBodyBytes : IsHook(path) ? MaxHookBodyBytes : null;
}
