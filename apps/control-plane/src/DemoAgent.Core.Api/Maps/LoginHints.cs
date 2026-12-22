using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Maps;

/// <summary>
/// Where the worker's login detection hints come from: the app's own settings (<c>PUT /v1/apps/{id}</c>, stored in
/// <c>target_apps.login_script</c>, ADR 0041) win field by field; otherwise the published map's (map import, ADR 0021).
/// </summary>
internal sealed record LoginHints(string[] LoginUrlGlobs, string HomeMarker)
{
    public const string GlobsProperty = "login_url_globs";
    public const string MarkerProperty = "home_marker";

    public static LoginHints Of(ProductMap map, TargetApp app)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(app);
        var own = OfApp(app);
        return new LoginHints(own.LoginUrlGlobs.Length > 0 ? own.LoginUrlGlobs : map.LoginUrlGlobs,
            own.HomeMarker.Length > 0 ? own.HomeMarker : map.HomeMarker ?? string.Empty);
    }

    /// <summary>The hints set on the app itself (empty when none).</summary>
    public static LoginHints OfApp(TargetApp app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return new LoginHints(Strings(app.LoginScript, GlobsProperty), String(app.LoginScript, MarkerProperty));
    }

    /// <summary>
    /// <paramref name="script"/> with the hints replaced where given (null keeps the stored value; an empty list or
    /// string clears it). Other keys of the login script are kept.
    /// </summary>
    public static JsonDocument? Merge(JsonDocument? script, string[]? globs, string? marker)
    {
        if (globs is null && marker is null)
        {
            return script;
        }

        var root = script?.RootElement.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(script.RootElement.GetRawText())!.AsObject()
            : new JsonObject();
        if (globs is not null)
        {
            root[GlobsProperty] = new JsonArray([.. globs.Select(g => (JsonNode?)JsonValue.Create(g))]);
        }

        if (marker is not null)
        {
            root[MarkerProperty] = marker;
        }

        return JsonDocument.Parse(root.ToJsonString());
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
