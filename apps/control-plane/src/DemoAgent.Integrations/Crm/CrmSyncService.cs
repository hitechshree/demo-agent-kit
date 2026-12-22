using System.Text.Json.Nodes;
using DemoAgent.Integrations.Data;
using DemoAgent.Integrations.OAuth;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;

namespace DemoAgent.Integrations.Crm;

/// <summary>
/// One CRM sync: credentials (refreshed on 401), custom fields on first use, upsert + note. Polly retries transient
/// and auth failures: 3 tries in all, exponential backoff with jitter (03-api.md section 6). Returns the delivery
/// log outcome; error text is the connector's (vendor, operation, status), never a response body.
/// </summary>
public sealed partial class CrmSyncService(CrmConnectorRegistry connectors, CrmCredentials credentials, IIntegrationStore store,
    IOptions<IntegrationsOptions> options, TimeProvider clock, ILogger<CrmSyncService> logger)
{
    public const int MaxTries = 3;

    public async Task<DeliveryResult> SyncAsync(IntegrationRecord integration, CrmLead lead, int previousAttempts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(integration);
        ArgumentNullException.ThrowIfNull(lead);
        var connector = connectors.Find(integration.Type);
        if (connector is null)
        {
            return Result(DeliveryResult.Failed, previousAttempts, null, $"{integration.Type}: no connector");
        }

        var tries = 0;
        var forceRefresh = false;
        var config = integration.Config;
        try
        {
            var result = await Pipeline().ExecuteAsync(async token =>
            {
                tries++;
                var connection = await credentials.ConnectionAsync(integration with { Config = config }, forceRefresh, token)
                    .ConfigureAwait(false);
                forceRefresh = false;
                try
                {
                    config = await EnsureFieldsAsync(connector, integration, connection, token).ConfigureAwait(false);
                    return await connector.UpsertLeadAsync(connection with { Config = config }, lead, token).ConfigureAwait(false);
                }
                catch (CrmException ex) when (ex.Failure == CrmFailure.Auth)
                {
                    forceRefresh = true;
                    throw;
                }
            }, ct).ConfigureAwait(false);
            return Result(DeliveryResult.Succeeded, previousAttempts + tries, null, null, result.RecordId);
        }
        catch (CrmException ex)
        {
            LogFailed(integration.Type, integration.TenantId, ex.Failure.ToString(), ex.StatusCode ?? 0, tries);
            if (ex.Message.Contains("reconnect", StringComparison.Ordinal))
            {
                await store.UpdateIntegrationAsync(integration.TenantId, integration.Id, config, "error", ex.Message, ct).ConfigureAwait(false);
            }

            return Result(DeliveryResult.Failed, previousAttempts + tries, ex.StatusCode, ex.Message);
        }
    }

    /// <summary>Creates the custom fields once per connection and stores what the connector reports in the config.</summary>
    public async Task<JsonObject> EnsureFieldsAsync(ICrmConnector connector, IntegrationRecord integration, CrmConnection connection,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(integration);
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.Config[CrmFields.FieldsReady] is JsonValue ready && ready.TryGetValue<bool>(out var done) && done)
        {
            return connection.Config;
        }

        var reported = await connector.EnsureFieldsAsync(connection, ct).ConfigureAwait(false);
        var merged = connection.Config.DeepClone().AsObject();
        foreach (var (key, value) in reported)
        {
            merged[key] = value?.DeepClone();
        }

        await store.UpdateIntegrationAsync(integration.TenantId, integration.Id, merged, "connected", null, ct).ConfigureAwait(false);
        return merged;
    }

    private ResiliencePipeline Pipeline() => new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = MaxTries - 1,
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            Delay = TimeSpan.FromMilliseconds(Math.Max(0, options.Value.CrmRetryBaseDelayMs)),
            ShouldHandle = new PredicateBuilder().Handle<CrmException>(e => e.Failure != CrmFailure.Permanent),
        })
        .Build();

    private DeliveryResult Result(string status, int attempts, int? code, string? error, string? externalId = null) =>
        new(status, attempts, null, code, error, externalId, clock.GetUtcNow());

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "CRM sync to {Type} failed for tenant {TenantId}: {Failure} (HTTP {Status}) after {Tries} tries")]
    private partial void LogFailed(string type, Guid tenantId, string failure, int status, int tries);
}
