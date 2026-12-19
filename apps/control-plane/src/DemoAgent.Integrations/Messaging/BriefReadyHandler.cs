using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Integrations.Crm;
using DemoAgent.Integrations.Data;
using DemoAgent.Integrations.Webhooks;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Options;

namespace DemoAgent.Integrations.Messaging;

/// <summary>
/// BriefReady (queue <c>brief.ready</c>, from PostProcessing, ADR 0019): syncs the lead to each CRM in
/// <c>crm_targets</c> that is still connected, records each sync in the delivery log, sets
/// <c>briefs.crm_sync_status</c>, and enqueues the <c>brief.ready</c> webhook. Idempotent on <c>brief_id</c>: a CRM
/// already synced (or skipped) for this brief is not called again; a failed one is tried again.
/// </summary>
public sealed partial class BriefReadyHandler(IIntegrationStore store, CrmSyncService sync, WebhookEnqueuer webhooks,
    IOptions<IntegrationsOptions> options, IntegrationsMetrics metrics, TimeProvider clock, ILogger<BriefReadyHandler> logger)
    : IMessageHandler<BriefReady>
{
    public async Task HandleAsync(BriefReady message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TenantId == Guid.Empty || message.BriefId == Guid.Empty)
        {
            LogIgnored(message.BriefId, "missing ids");
            return;
        }

        var lead = await store.LeadAsync(message.TenantId, message.BriefId, ct).ConfigureAwait(false);
        if (lead is null)
        {
            LogIgnored(message.BriefId, "no such brief for this tenant");
            return;
        }

        var connected = await store.ConnectedAsync(message.TenantId, ct).ConfigureAwait(false);
        var detail = new JsonObject();
        foreach (var type in message.CrmTargets.Select(ContractEnums.Wire).Distinct(StringComparer.Ordinal))
        {
            var integration = connected.FirstOrDefault(i => i.Type == type);
            detail[type] = integration is null
                ? new JsonObject { ["status"] = DeliveryResult.Skipped, ["error"] = "not connected" }
                : await SyncOneAsync(integration, lead, ct).ConfigureAwait(false);
        }

        await store.SetBriefSyncAsync(message.TenantId, message.BriefId, Overall(detail), detail, ct).ConfigureAwait(false);
        await webhooks.EnqueueAsync(message.TenantId, WebhookEvents.BriefReady, message.BriefId, lead.SessionId,
            BriefData(lead), ct).ConfigureAwait(false);
    }

    /// <summary>synced when every CRM succeeded; failed when any failed; skipped when none was attempted.</summary>
    public static string Overall(JsonObject detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        var statuses = detail.Select(d => d.Value?["status"]?.GetValue<string>()).ToList();
        return statuses.Contains(DeliveryResult.Failed) ? "failed"
            : statuses.Contains(DeliveryResult.Succeeded) ? "synced"
            : "skipped";
    }

    private async Task<JsonObject> SyncOneAsync(IntegrationRecord integration, LeadSource lead, CancellationToken ct)
    {
        var (delivery, created) = await store.StartDeliveryAsync(integration.TenantId,
            new NewDelivery(integration.Id, "crm", WebhookEvents.BriefReady, lead.BriefId, lead.SessionId, null, null), ct)
            .ConfigureAwait(false);
        if (!created && delivery.Status is DeliveryResult.Succeeded or DeliveryResult.Skipped)
        {
            return new JsonObject { ["status"] = delivery.Status, ["delivery_id"] = delivery.Id.ToString("D") };
        }

        var link = new Uri($"{options.Value.AdminConsoleUrl.TrimEnd('/')}/sessions/{lead.SessionId:D}");
        var crmLead = CrmLeadMapper.Map(lead, link, clock.GetUtcNow());
        var result = crmLead is null
            ? new DeliveryResult(DeliveryResult.Skipped, delivery.Attempts, null, null, "visitor has no email", null, clock.GetUtcNow())
            : await sync.SyncAsync(integration, crmLead, delivery.Attempts, ct).ConfigureAwait(false);
        await store.FinishAttemptAsync(integration.TenantId, delivery.Id, result, ct).ConfigureAwait(false);
        metrics.Delivery("crm", integration.Type, result.Status);
        var entry = new JsonObject { ["status"] = result.Status, ["delivery_id"] = delivery.Id.ToString("D") };
        if (result.Error is not null)
        {
            entry["error"] = result.Error;
        }

        return entry;
    }

    /// <summary>The webhook's data: ids, score and the stored brief (already PII-masked by PostProcessing).</summary>
    private static JsonObject BriefData(LeadSource lead)
    {
        var data = new JsonObject
        {
            ["session_id"] = lead.SessionId.ToString("D"),
            ["brief_id"] = lead.BriefId.ToString("D"),
            ["lead_score"] = lead.LeadScore,
        };
        try
        {
            data["brief"] = JsonNode.Parse(lead.BriefJson);
        }
        catch (JsonException)
        {
            data["brief"] = null;
        }

        return data;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignored BriefReady for brief {BriefId}: {Reason}")]
    private partial void LogIgnored(Guid briefId, string reason);
}
