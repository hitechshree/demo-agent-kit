using System.Text.Json.Nodes;
using DemoAgent.Integrations.Data;

namespace DemoAgent.Integrations.Webhooks;

/// <summary>
/// Records one delivery per connected webhook endpoint subscribed to the event (config
/// <c>{"url": "...", "events": [...]}</c>), due now. The same event id twice is a no-op (unique per endpoint).
/// </summary>
public sealed class WebhookEnqueuer(IIntegrationStore store, TimeProvider clock)
{
    public const string WebhookType = "webhook";

    public async Task<int> EnqueueAsync(Guid tenantId, string eventType, Guid eventId, Guid? sessionId, JsonObject data,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        var endpoints = (await store.ConnectedAsync(tenantId, ct).ConfigureAwait(false))
            .Where(i => i.Type == WebhookType && Subscribed(i.Config, eventType))
            .ToList();
        if (endpoints.Count == 0)
        {
            return 0;
        }

        var now = clock.GetUtcNow();
        var body = WebhookEnvelope.Build(eventId, eventType, now, data);
        var created = 0;
        foreach (var endpoint in endpoints)
        {
            var (_, isNew) = await store.StartDeliveryAsync(tenantId,
                new NewDelivery(endpoint.Id, "webhook", eventType, eventId, sessionId, body, now), ct).ConfigureAwait(false);
            created += isNew ? 1 : 0;
        }

        return created;
    }

    public static bool Subscribed(JsonObject config, string eventType)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config["events"] is JsonArray events
            && events.Any(e => e is JsonValue v && v.TryGetValue<string>(out var s) && s == eventType);
    }
}
