using System.Text.Json;
using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Maps;

/// <summary>
/// The worker's login hints. They live on the map version since the import format (ADR 0021); maps created before it
/// have none, so the app's <c>login_script</c> document (<c>{login_url_globs, home_marker}</c>) is the fallback.
/// </summary>
internal sealed record LoginHints(string[] LoginUrlGlobs, string HomeMarker)
{
    public static LoginHints Of(ProductMap map, TargetApp app)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(app);
        if (map.LoginUrlGlobs.Length > 0 || !string.IsNullOrEmpty(map.HomeMarker))
        {
            return new LoginHints(map.LoginUrlGlobs, map.HomeMarker ?? string.Empty);
        }

        return OfApp(app);
    }

    /// <summary>The app's own hints (<c>login_script</c>), for an app without any map version yet.</summary>
    public static LoginHints OfApp(TargetApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return new LoginHints(Strings(app.LoginScript, "login_url_globs"), String(app.LoginScript, "home_marker"));
    }

    private static string[] Strings(JsonDocument? script, string property) =>
        script?.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)]
            : [];

    private static string String(JsonDocument? script, string property) =>
        script?.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
