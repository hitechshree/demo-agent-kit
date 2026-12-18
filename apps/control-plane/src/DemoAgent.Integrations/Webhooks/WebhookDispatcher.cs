using DemoAgent.Integrations.Data;
using Microsoft.Extensions.Options;

namespace DemoAgent.Integrations.Webhooks;

/// <summary>
/// Polls for due webhook deliveries (ops claim with a lease, so several instances never send the same attempt at
/// once) and processes them under their tenants. A crash leaves the lease to expire and the attempt is retried.
/// </summary>
public sealed partial class WebhookDispatcher(IOpsQueries ops, IServiceScopeFactory scopes, IOptions<IntegrationsOptions> options,
    TimeProvider clock, ILogger<WebhookDispatcher> logger) : BackgroundService
{
    public const int BatchSize = 20;
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    /// <summary>Claims and processes one batch; returns how many were claimed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var claimed = await ops.ClaimDueWebhooksAsync(BatchSize, Lease, ct).ConfigureAwait(false);
        foreach (var delivery in claimed)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<WebhookDeliveryProcessor>().ProcessAsync(delivery, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogProcessFailed(delivery.Id, ex.GetType().Name);
            }
        }

        return claimed.Count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idle = TimeSpan.FromSeconds(Math.Clamp(options.Value.WebhookPollSeconds, 1, 300));
        while (!stoppingToken.IsCancellationRequested)
        {
            var claimed = 0;
            try
            {
                claimed = await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogPollFailed(ex.GetType().Name);
            }

            if (claimed < BatchSize)
            {
                await Task.Delay(idle, clock, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Webhook delivery {DeliveryId} could not be processed: {Error}")]
    private partial void LogProcessFailed(Guid deliveryId, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Webhook poll failed: {Error}")]
    private partial void LogPollFailed(string error);
}
