using System.Text.Json.Nodes;
using DemoAgent.Integrations.Webhooks;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;

namespace DemoAgent.Integrations.Messaging;

/// <summary>SessionCompleted (own queue <c>session.completed.integrations</c>) -> <c>session.ended</c> webhook (event id = session id).</summary>
public sealed class SessionCompletedWebhookHandler(WebhookEnqueuer webhooks) : IMessageHandler<SessionCompleted>
{
    public async Task HandleAsync(SessionCompleted message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TenantId == Guid.Empty || message.SessionId == Guid.Empty)
        {
            return;
        }

        var data = new JsonObject
        {
            ["session_id"] = message.SessionId.ToString("D"),
            ["ended_at"] = message.EndedAt.ToUniversalTime().ToString("O"),
            ["end_reason"] = ContractEnums.Wire(message.EndReason),
        };
        await webhooks.EnqueueAsync(message.TenantId, WebhookEvents.SessionEnded, message.SessionId, message.SessionId, data, ct)
            .ConfigureAwait(false);
    }
}
