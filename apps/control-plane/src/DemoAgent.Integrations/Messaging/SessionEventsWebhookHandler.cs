using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Integrations.Webhooks;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;

namespace DemoAgent.Integrations.Messaging;

/// <summary>
/// Worker event batches (own queue <c>session.events.integrations</c>): <c>session.started</c> -> <c>session.started</c>
/// webhook, <c>booking.made</c> -> <c>meeting.booked</c>. Event id = the worker's event id. Only whitelisted, non-personal
/// payload fields are forwarded.
/// </summary>
public sealed class SessionEventsWebhookHandler(WebhookEnqueuer webhooks) : IMessageHandler<SessionEventBatch>
{
    private static readonly string[] BookingFields = ["provider", "slot_iso"];

    public async Task HandleAsync(SessionEventBatch message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TenantId == Guid.Empty)
        {
            return;
        }

        foreach (var e in message.Events.Where(e => e.SessionId == message.SessionId))
        {
            var type = ContractEnums.Wire(e.Type);
            var data = new JsonObject { ["session_id"] = e.SessionId.ToString("D") };
            switch (type)
            {
                case "session.started":
                    data["started_at"] = e.Ts.ToUniversalTime().ToString("O");
                    await webhooks.EnqueueAsync(message.TenantId, WebhookEvents.SessionStarted, e.EventId, e.SessionId, data, ct)
                        .ConfigureAwait(false);
                    break;
                case "booking.made":
                    data["booked_at"] = e.Ts.ToUniversalTime().ToString("O");
                    CopyStrings(e.Payload, data, BookingFields);
                    await webhooks.EnqueueAsync(message.TenantId, WebhookEvents.MeetingBooked, e.EventId, e.SessionId, data, ct)
                        .ConfigureAwait(false);
                    break;
                default:
                    break;
            }
        }
    }

    private static void CopyStrings(JsonElement payload, JsonObject target, string[] names)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var name in names)
        {
            if (payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 100)
            {
                target[name] = value.GetString();
            }
        }
    }
}
