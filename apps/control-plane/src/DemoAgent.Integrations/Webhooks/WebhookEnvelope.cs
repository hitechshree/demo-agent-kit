using System.Text.Json.Nodes;

namespace DemoAgent.Integrations.Webhooks;

/// <summary>The body <c>{ "id", "type", "created_at", "data" }</c>; <c>id</c> is the event id (same for every endpoint, for de-duplication).</summary>
public static class WebhookEnvelope
{
    public static string Build(Guid eventId, string type, DateTimeOffset createdAt, JsonObject data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return new JsonObject
        {
            ["id"] = eventId.ToString("D"),
            ["type"] = type,
            ["created_at"] = createdAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
            ["data"] = data,
        }.ToJsonString();
    }
}
