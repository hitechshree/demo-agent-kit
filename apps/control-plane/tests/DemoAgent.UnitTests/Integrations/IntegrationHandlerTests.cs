extern alias integrations;

using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Shared.Contracts;
using integrations::DemoAgent.Integrations;
using integrations::DemoAgent.Integrations.Crm;
using integrations::DemoAgent.Integrations.Data;
using integrations::DemoAgent.Integrations.Messaging;
using integrations::DemoAgent.Integrations.OAuth;
using integrations::DemoAgent.Integrations.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Integrations;

public sealed class IntegrationHandlerTests : IDisposable
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private readonly MemoryStore _store = new();
    private readonly MemorySecrets _secrets = new();
    private readonly TestClock _clock = TestOptions.Clock();
    private readonly FakeCrmConnector _hubspot = new("hubspot");
    private readonly FakeCrmConnector _zoho = new("zoho");
    private readonly ServiceProvider _meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly IntegrationsMetrics _metrics;

    public IntegrationHandlerTests() =>
        _metrics = new IntegrationsMetrics(_meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>());

    public void Dispose()
    {
        _metrics.Dispose();
        _meters.Dispose();
    }

    [Fact]
    public async Task BriefReady_syncs_connected_crms_skips_others_and_enqueues_webhook()
    {
        var (briefId, sessionId) = AddLead("priya@acme.com");
        await ConnectAsync("hubspot");
        _store.Add(Tenant, "webhook", new JsonObject { ["url"] = "https://h.test/x", ["events"] = new JsonArray("brief.ready") }, "w");

        await Handler().HandleAsync(Brief(briefId, sessionId, Crm_targets.Hubspot, Crm_targets.Salesforce, Crm_targets.Hubspot), default);

        var (status, detail) = _store.BriefSync[briefId];
        Assert.Equal("synced", status);
        Assert.Equal("succeeded", (string?)detail["hubspot"]!["status"]);
        Assert.Equal("skipped", (string?)detail["salesforce"]!["status"]);
        Assert.Single(_hubspot.Contacts);
        var webhook = Assert.Single(_store.Deliveries.Values, d => d.Kind == "webhook");
        var data = JsonNode.Parse(webhook.PayloadJson!)!["data"]!;
        Assert.Equal(briefId.ToString("D"), (string?)data["brief_id"]);
        Assert.Equal("j***@acme.com", (string?)data["brief"]!["buyer"]!["email_masked"]);
        Assert.Null(data["brief"]!["buyer"]!["email"]);
        Assert.DoesNotContain("priya@acme.com", webhook.PayloadJson, StringComparison.Ordinal);

        // Redelivery: the synced CRM is not called again.
        await Handler().HandleAsync(Brief(briefId, sessionId, Crm_targets.Hubspot), default);
        Assert.Single(_hubspot.Notes);
    }

    [Fact]
    public async Task BriefReady_failed_crm_is_tried_again_on_redelivery()
    {
        var (briefId, sessionId) = AddLead("priya@acme.com");
        await ConnectAsync("zoho");
        _zoho.FailNext(CrmFailure.Permanent);

        await Handler().HandleAsync(Brief(briefId, sessionId, Crm_targets.Zoho), default);
        Assert.Equal("failed", _store.BriefSync[briefId].Status);

        await Handler().HandleAsync(Brief(briefId, sessionId, Crm_targets.Zoho), default);
        Assert.Equal("synced", _store.BriefSync[briefId].Status);
        Assert.Single(_store.Deliveries.Values, d => d.Kind == "crm");
    }

    [Fact]
    public async Task BriefReady_without_email_is_skipped_and_unknown_brief_ignored()
    {
        var (briefId, sessionId) = AddLead(null);
        await ConnectAsync("hubspot");
        await Handler().HandleAsync(Brief(briefId, sessionId, Crm_targets.Hubspot), default);
        Assert.Equal("skipped", _store.BriefSync[briefId].Status);
        Assert.Empty(_hubspot.Contacts);

        await Handler().HandleAsync(Brief(Guid.CreateVersion7(), sessionId, Crm_targets.Hubspot), default);
        await Handler().HandleAsync(Brief(Guid.Empty, sessionId, Crm_targets.Hubspot), default);
        Assert.Single(_store.BriefSync);
    }

    [Theory]
    [InlineData(new[] { "succeeded", "failed" }, "failed")]
    [InlineData(new[] { "succeeded", "skipped" }, "synced")]
    [InlineData(new[] { "skipped" }, "skipped")]
    [InlineData(new string[0], "skipped")]
    public void Overall_status(string[] statuses, string expected)
    {
        var detail = new JsonObject();
        for (var i = 0; i < statuses.Length; i++)
        {
            detail["c" + i] = new JsonObject { ["status"] = statuses[i] };
        }

        Assert.Equal(expected, BriefReadyHandler.Overall(detail));
    }

    [Fact]
    public async Task Session_completed_and_events_enqueue_webhooks_with_whitelisted_fields()
    {
        _store.Add(Tenant, "webhook", new JsonObject
        {
            ["url"] = "https://h.test/x", ["events"] = new JsonArray("session.ended", "session.started", "meeting.booked"),
        }, "w");
        var sessionId = Guid.CreateVersion7();
        var enqueuer = new WebhookEnqueuer(_store, _clock);

        await new SessionCompletedWebhookHandler(enqueuer).HandleAsync(new SessionCompleted(null, null, 0, EndReason.Buyer_left, _clock.Now,
            Guid.CreateVersion7(), null, null, null, 1, _clock.Now, sessionId, Tenant, null, new Usage(0, 0, 0, 0, 0, 0, 0, 0)), default);
        var booking = JsonSerializer.SerializeToElement(new { provider = "calendly", slot_iso = "2026-12-20T10:00:00Z", email = "a@b.com" });
        var events = new SessionEventBatch(null,
        [
            Event(sessionId, SessionEventType.Session_started, default),
            Event(sessionId, SessionEventType.Booking_made, booking),
            Event(sessionId, SessionEventType.Utterance_final, default),
            Event(Guid.CreateVersion7(), SessionEventType.Session_started, default),
        ], Guid.CreateVersion7(), 1, _clock.Now, sessionId, Tenant);
        await new SessionEventsWebhookHandler(enqueuer).HandleAsync(events, default);
        await new SessionEventsWebhookHandler(enqueuer).HandleAsync(
            new SessionEventBatch(null, events.Events, Guid.CreateVersion7(), 1, _clock.Now, sessionId, Guid.Empty), default);

        var types = _store.Deliveries.Values.Select(d => d.EventType).Order().ToArray();
        Assert.Equal(["meeting.booked", "session.ended", "session.started"], types);
        var booked = JsonNode.Parse(_store.Deliveries.Values.Single(d => d.EventType == "meeting.booked").PayloadJson!)!["data"]!;
        Assert.Equal("calendly", (string?)booked["provider"]);
        Assert.Null(booked["email"]);
        var ended = JsonNode.Parse(_store.Deliveries.Values.Single(d => d.EventType == "session.ended").PayloadJson!)!["data"]!;
        Assert.Equal("buyer_left", (string?)ended["end_reason"]);
    }

    private static SessionEvent Event(Guid sessionId, SessionEventType type, JsonElement payload) =>
        new(SessionEventActor.System, Guid.CreateVersion7(), null, payload, sessionId, null, DateTimeOffset.UnixEpoch, null, type);

    private (Guid BriefId, Guid SessionId) AddLead(string? email)
    {
        var briefId = Guid.CreateVersion7();
        var sessionId = Guid.CreateVersion7();
        _store.Leads[briefId] = new LeadSource(briefId, sessionId, email, "Priya Raman", "Acme", "CFO", "hot", "Summary", "Call",
            """{"buyer":{"name":"Priya Raman","email_masked":"j***@acme.com"},"summary":"Summary"}""");
        return (briefId, sessionId);
    }

    private async Task ConnectAsync(string type)
    {
        var secretRef = CrmCredentials.OAuthSecretRef(Tenant, type);
        await _secrets.SetAsync(secretRef, new Dictionary<string, string>
        {
            [CrmCredentials.AccessToken] = "a", [CrmCredentials.RefreshToken] = "r",
            [CrmCredentials.ExpiresAt] = _clock.Now.AddHours(1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
        }, default);
        _store.Add(Tenant, type, new JsonObject { [CrmFields.FieldsReady] = true }, secretRef);
    }

    private static BriefReady Brief(Guid briefId, Guid sessionId, params Crm_targets[] targets) =>
        new(briefId, null, targets, LeadScore.Hot, Guid.CreateVersion7(), 1, DateTimeOffset.UnixEpoch, sessionId, Tenant, null);

    private BriefReadyHandler Handler()
    {
        var options = TestOptions.Create();
        var credentials = new CrmCredentials(_secrets, new FakeOAuthTokenClient(), options, _clock);
        var sync = new CrmSyncService(new CrmConnectorRegistry([_hubspot, _zoho]), credentials, _store, options, _clock,
            NullLogger<CrmSyncService>.Instance);
        return new BriefReadyHandler(_store, sync, new WebhookEnqueuer(_store, _clock), options, _metrics, _clock,
            NullLogger<BriefReadyHandler>.Instance);
    }
}
