extern alias integrations;

using System.Net;
using System.Text.Json.Nodes;
using integrations::DemoAgent.Integrations;
using integrations::DemoAgent.Integrations.Data;
using integrations::DemoAgent.Integrations.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Integrations;

public sealed class WebhookTests : IDisposable
{
    private const string Url = "https://hooks.tenant.test/demo";
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private readonly MemoryStore _store = new();
    private readonly MemorySecrets _secrets = new();
    private readonly TestClock _clock = TestOptions.Clock();
    private readonly ServiceProvider _meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly IntegrationsMetrics _metrics;

    public WebhookTests() => _metrics = new IntegrationsMetrics(_meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>());

    public void Dispose()
    {
        _metrics.Dispose();
        _meters.Dispose();
    }

    [Fact]
    public void Signature_matches_the_documented_format_and_verifies()
    {
        var header = WebhookSigner.Sign("whsec_x", 1_765_000_000, """{"id":"1"}""");
        // hex(hmac_sha256("whsec_x", "1765000000.{"id":"1"}")) computed independently:
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(
            "whsec_x"u8.ToArray(), System.Text.Encoding.UTF8.GetBytes("1765000000." + """{"id":"1"}""")));
        Assert.Equal("t=1765000000,v1=" + expected, header);
        var at = DateTimeOffset.FromUnixTimeSeconds(1_765_000_100);
        Assert.True(WebhookSigner.Verify("whsec_x", header, """{"id":"1"}""", at, WebhookSigner.DefaultTolerance));
        Assert.False(WebhookSigner.Verify("whsec_x", header, """{"id":"2"}""", at, WebhookSigner.DefaultTolerance));
        Assert.False(WebhookSigner.Verify("other", header, """{"id":"1"}""", at, WebhookSigner.DefaultTolerance));
        Assert.False(WebhookSigner.Verify("whsec_x", header, """{"id":"1"}""", at.AddHours(1), WebhookSigner.DefaultTolerance));
        Assert.False(WebhookSigner.Verify("whsec_x", "v1=abc", "{}", at, WebhookSigner.DefaultTolerance));
        Assert.False(WebhookSigner.Verify("whsec_x", null, "{}", at, WebhookSigner.DefaultTolerance));
        Assert.StartsWith("whsec_", WebhookSigner.NewSecret(), StringComparison.Ordinal);
    }

    [Fact]
    public void Envelope_has_id_type_created_at_and_data()
    {
        var id = Guid.CreateVersion7();
        var body = JsonNode.Parse(WebhookEnvelope.Build(id, "brief.ready", _clock.Now, new JsonObject { ["x"] = 1 }))!;
        Assert.Equal(id.ToString("D"), (string?)body["id"]);
        Assert.Equal("brief.ready", (string?)body["type"]);
        Assert.Equal("2026-12-16T10:00:00.000Z", (string?)body["created_at"]);
        Assert.Equal(1, (int?)body["data"]!["x"]);
    }

    [Fact]
    public void Retry_schedule_is_1m_5m_30m_2h_6h_then_give_up()
    {
        var now = _clock.Now;
        Assert.Equal(now.AddMinutes(1), RetrySchedule.Next(1, now));
        Assert.Equal(now.AddMinutes(5), RetrySchedule.Next(2, now));
        Assert.Equal(now.AddMinutes(30), RetrySchedule.Next(3, now));
        Assert.Equal(now.AddHours(2), RetrySchedule.Next(4, now));
        Assert.Equal(now.AddHours(6), RetrySchedule.Next(5, now));
        Assert.Null(RetrySchedule.Next(6, now));
        Assert.Equal(6, RetrySchedule.MaxAttempts);
    }

    [Theory]
    [InlineData("https://hooks.tenant.test/x", false, null)]
    [InlineData("http://hooks.tenant.test/x", false, "https required")]
    [InlineData("http://hooks.tenant.test/x", true, null)]
    [InlineData("https://user:pw@hooks.tenant.test/x", false, "credentials in URL")]
    [InlineData("https://169.254.169.254/latest", false, "address not allowed")]
    [InlineData("https://[::1]/x", false, "address not allowed")]
    [InlineData("https://127.0.0.1/x", true, null)]
    [InlineData("not a url", false, "invalid URL")]
    public void Guard_checks_urls(string url, bool allowPrivate, string? reason) =>
        Assert.Equal(reason, new WebhookTargetGuard(allowPrivate).CheckUrl(url));

    [Fact]
    public async Task Guard_resolves_only_to_public_addresses()
    {
        var guard = new WebhookTargetGuard(false);
        await Assert.ThrowsAsync<HttpRequestException>(() => guard.ResolveAsync("10.0.0.5", default));
        await Assert.ThrowsAsync<HttpRequestException>(() => guard.ResolveAsync("localhost", default));
        Assert.Equal([IPAddress.Parse("93.184.216.34")], await guard.ResolveAsync("93.184.216.34", default));
        Assert.Equal([IPAddress.Loopback], await new WebhookTargetGuard(true).ResolveAsync("127.0.0.1", default));
        var handler = guard.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        handler.Dispose();
    }

    [Fact]
    public async Task Sender_posts_signed_body_with_headers()
    {
        var handler = new RecordingHandler().On(HttpMethod.Post, "/demo", HttpStatusCode.NoContent);
        var delivery = Guid.CreateVersion7();
        var attempt = await Sender(handler).SendAsync(Url, """{"a":1}""", "whsec_s", "brief.ready", delivery, default);
        Assert.Equal(new WebhookAttempt(true, 204, null), attempt);
        var request = handler.Requests[0].Request;
        var signature = request.Headers.GetValues(WebhookEvents.SignatureHeader).Single();
        Assert.True(WebhookSigner.Verify("whsec_s", signature, """{"a":1}""", _clock.Now, WebhookSigner.DefaultTolerance));
        Assert.Equal("brief.ready", request.Headers.GetValues(WebhookEvents.EventHeader).Single());
        Assert.Equal(delivery.ToString("D"), request.Headers.GetValues(WebhookEvents.DeliveryHeader).Single());
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "HTTP 500")]
    [InlineData(HttpStatusCode.Found, "HTTP 302 (redirects are not followed)")]
    public async Task Sender_reports_failures_by_status(HttpStatusCode status, string error)
    {
        var handler = new RecordingHandler().On(HttpMethod.Post, "/demo", status, """{"echo":"secret"}""");
        var attempt = await Sender(handler).SendAsync(Url, "{}", "s", "x.y", Guid.Empty, default);
        Assert.False(attempt.Success);
        Assert.Equal(error, attempt.Error);
    }

    [Fact]
    public async Task Sender_refuses_unsafe_url_without_a_request()
    {
        var handler = new RecordingHandler();
        var attempt = await Sender(handler).SendAsync("http://10.0.0.1/x", "{}", "s", "x.y", Guid.Empty, default);
        Assert.Equal("refused: https required", attempt.Error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Enqueue_only_for_subscribed_connected_endpoints_and_once_per_event()
    {
        _store.Add(Tenant, "webhook", Config("brief.ready", "session.ended"), "w1");
        _store.Add(Tenant, "webhook", Config("session.started"), "w2");
        _store.Add(Tenant, "webhook", Config("brief.ready"), "w3", status: "disconnected");
        _store.Add(Tenant, "hubspot", Config("brief.ready"));
        var enqueuer = new WebhookEnqueuer(_store, _clock);
        var eventId = Guid.CreateVersion7();

        Assert.Equal(1, await enqueuer.EnqueueAsync(Tenant, "brief.ready", eventId, null, new JsonObject(), default));
        Assert.Equal(0, await enqueuer.EnqueueAsync(Tenant, "brief.ready", eventId, null, new JsonObject(), default));
        Assert.Equal(0, await enqueuer.EnqueueAsync(Guid.CreateVersion7(), "brief.ready", eventId, null, new JsonObject(), default));
        var delivery = Assert.Single(_store.Deliveries.Values);
        Assert.Equal("webhook", delivery.Kind);
        Assert.Equal(eventId.ToString("D"), (string?)JsonNode.Parse(delivery.PayloadJson!)!["id"]);
    }

    [Fact]
    public async Task Processor_success_failure_and_dead_letter()
    {
        var (delivery, endpoint) = await PendingAsync();
        var handler = new RecordingHandler().OnceThen(HttpMethod.Post, "/demo", (HttpStatusCode.ServiceUnavailable, null), (HttpStatusCode.OK, null));
        var processor = Processor(handler);

        await processor.ProcessAsync(new ClaimedDelivery(Tenant, delivery.Id), default);
        var first = _store.Results[delivery.Id];
        Assert.Equal((DeliveryResult.Pending, 1, 503), (first.Status, first.Attempts, first.StatusCode));
        Assert.Equal(_clock.Now.AddMinutes(1), first.NextAttemptAt);

        await processor.ProcessAsync(new ClaimedDelivery(Tenant, delivery.Id), default);
        Assert.Equal(DeliveryResult.Succeeded, _store.Results[delivery.Id].Status);
        Assert.Equal(2, _store.Results[delivery.Id].Attempts);

        // Not pending any more: nothing is sent.
        await processor.ProcessAsync(new ClaimedDelivery(Tenant, delivery.Id), default);
        Assert.Equal(2, handler.Requests.Count);

        _store.Deliveries[delivery.Id] = _store.Deliveries[delivery.Id] with { Status = "pending", Attempts = 5 };
        var failing = Processor(new RecordingHandler().On(HttpMethod.Post, "/demo", HttpStatusCode.BadRequest));
        await failing.ProcessAsync(new ClaimedDelivery(Tenant, delivery.Id), default);
        Assert.Equal(DeliveryResult.Failed, _store.Results[delivery.Id].Status);
        Assert.Null(_store.Results[delivery.Id].NextAttemptAt);
        Assert.NotNull(endpoint);
    }

    [Fact]
    public async Task Processor_fails_disconnected_endpoint_and_retries_missing_secret()
    {
        var (delivery, endpoint) = await PendingAsync();
        _secrets.Values.Clear();
        var handler = new RecordingHandler();
        await Processor(handler).ProcessAsync(new ClaimedDelivery(Tenant, delivery.Id), default);
        Assert.Equal(DeliveryResult.Pending, _store.Results[delivery.Id].Status);
        Assert.Equal("signing secret missing", _store.Results[delivery.Id].Error);

        _store.Deliveries[delivery.Id] = _store.Deliveries[delivery.Id] with { Status = "pending" };
        _store.Integrations[0] = endpoint with { Status = "disconnected" };
        await Processor(handler).ProcessAsync(new ClaimedDelivery(Tenant, delivery.Id), default);
        Assert.Equal(DeliveryResult.Failed, _store.Results[delivery.Id].Status);
        Assert.Equal("endpoint disconnected", _store.Results[delivery.Id].Error);
        Assert.Empty(handler.Requests);

        // Another tenant's claim finds nothing.
        await Processor(handler).ProcessAsync(new ClaimedDelivery(Guid.CreateVersion7(), delivery.Id), default);
    }

    [Fact]
    public async Task Dispatcher_processes_each_claimed_delivery()
    {
        var (delivery, _) = await PendingAsync();
        var ops = new FakeOps();
        ops.Claims.Enqueue([new ClaimedDelivery(Tenant, delivery.Id), new ClaimedDelivery(Tenant, Guid.CreateVersion7())]);
        var handler = new RecordingHandler().On(HttpMethod.Post, "/demo", HttpStatusCode.OK);
        var services = new ServiceCollection();
        services.AddSingleton(Processor(handler));
        await using var provider = services.BuildServiceProvider();
        var dispatcher = new WebhookDispatcher(ops, provider.GetRequiredService<IServiceScopeFactory>(), TestOptions.Create(), _clock,
            NullLogger<WebhookDispatcher>.Instance);

        Assert.Equal(2, await dispatcher.RunOnceAsync(default));
        Assert.Equal(0, await dispatcher.RunOnceAsync(default));
        Assert.Equal(DeliveryResult.Succeeded, _store.Results[delivery.Id].Status);
    }

    private async Task<(DeliveryRecord Delivery, IntegrationRecord Endpoint)> PendingAsync()
    {
        var endpoint = _store.Add(Tenant, "webhook", new JsonObject { ["url"] = Url, ["events"] = new JsonArray("brief.ready") }, "wsec");
        _secrets.Values["wsec"] = new Dictionary<string, string> { [WebhookDeliveryProcessor.SigningSecretKey] = "whsec_t" };
        await new WebhookEnqueuer(_store, _clock).EnqueueAsync(Tenant, "brief.ready", Guid.CreateVersion7(), null, new JsonObject(), default);
        return (_store.Deliveries.Values.Single(), endpoint);
    }

    private static JsonObject Config(params string[] events) =>
        new() { ["url"] = Url, ["events"] = new JsonArray([.. events.Select(e => (JsonNode)e)]) };

    private WebhookSender Sender(RecordingHandler handler) => new(new HttpClient(handler), new WebhookTargetGuard(false), _clock);

    private WebhookDeliveryProcessor Processor(RecordingHandler handler) =>
        new(_store, _secrets, Sender(handler), _clock, _metrics, NullLogger<WebhookDeliveryProcessor>.Instance);
}
