using System.Text.Json.Nodes;

namespace DemoAgent.Integrations.Crm;

/// <summary>
/// What a connector needs for one call: the access token (or API key) from the secret store, and the integration's
/// non-secret config (instance URL, API domain, field names).
/// </summary>
public sealed record CrmConnection(string Type, string AccessToken, JsonObject Config)
{
    public string? Setting(string key) => Config[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
