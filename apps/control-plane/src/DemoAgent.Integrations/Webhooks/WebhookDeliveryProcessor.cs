using System.Text.Json.Nodes;
using DemoAgent.Integrations.Data;
using DemoAgent.Shared.Secrets;

namespace DemoAgent.Integrations.Webhooks;

/// <summary>
/// One attempt of a claimed delivery, under its tenant: loads the endpoint and its signing secret (secret store),
/// POSTs, and writes the outcome with the next retry time or <c>failed</c> after the last attempt (dead-lettered;
/// visible and retriable in the delivery log API).
/// </summary>
public sealed partial class WebhookDeliveryProcessor(IIntegrationStore store, ISecretStore secrets, WebhookSender sender,
    TimeProvider clock, IntegrationsMetrics metrics, ILogger<WebhookDeliveryProcessor> logger)
{
    public const string SigningSecretKey = "signing_secret";

    public async Task ProcessAsync(ClaimedDelivery claimed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claimed);
        var delivery = await store.LoadDeliveryAsync(claimed.TenantId, claimed.Id, ct).ConfigureAwait(false);
        if (delivery is not { Status: DeliveryResult.Pending, Kind: "webhook", PayloadJson: { } body })
        {
            return;
        }

        var attempts = delivery.Attempts + 1;
        var endpoint = await store.FindAsync(claimed.TenantId, delivery.IntegrationId, ct).ConfigureAwait(false);
        WebhookAttempt attempt;
        if (endpoint is not { Status: "connected", Type: WebhookEnqueuer.WebhookType } || Url(endpoint.Config) is not { } url)
        {
            attempt = new WebhookAttempt(false, null, "endpoint disconnected");
            attempts = RetrySchedule.MaxAttempts;
        }
        else if (endpoint.SecretRef is null
                 || (await secrets.GetAsync(endpoint.SecretRef, ct).ConfigureAwait(false))?.GetValueOrDefault(SigningSecretKey) is not { Length: > 0 } secret)
        {
            attempt = new WebhookAttempt(false, null, "signing secret missing");
        }
        else
        {
            attempt = await sender.SendAsync(url, body, secret, delivery.EventType, delivery.Id, ct).ConfigureAwait(false);
        }

        var now = clock.GetUtcNow();
        var next = attempt.Success ? null : RetrySchedule.Next(attempts, now);
        var status = attempt.Success ? DeliveryResult.Succeeded : next is null ? DeliveryResult.Failed : DeliveryResult.Pending;
        await store.FinishAttemptAsync(claimed.TenantId, delivery.Id,
            new DeliveryResult(status, attempts, next, attempt.StatusCode, attempt.Error, null, now), ct).ConfigureAwait(false);
        metrics.Delivery("webhook", delivery.EventType, status);
        if (!attempt.Success)
        {
            LogFailed(delivery.Id, claimed.TenantId, attempts, attempt.StatusCode ?? 0, status);
        }
    }

    private static string? Url(JsonObject config) => config["url"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Webhook delivery {DeliveryId} (tenant {TenantId}) attempt {Attempt} failed with HTTP {Status}; now {Status2}")]
    private partial void LogFailed(Guid deliveryId, Guid tenantId, int attempt, int status, string status2);
}
