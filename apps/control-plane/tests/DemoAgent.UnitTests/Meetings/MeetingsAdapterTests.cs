extern alias meetings;

using System.Net;
using System.Text;
using System.Text.Json;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Secrets;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using meetings::DemoAgent.Meetings.Messaging;
using meetings::DemoAgent.Meetings.Notifications;
using meetings::DemoAgent.Meetings.Security;
using meetings::DemoAgent.Meetings.Transport;
using meetings::DemoAgent.Meetings.Webhooks;

namespace DemoAgent.UnitTests.Meetings;

public sealed class MeetingsAdapterTests
{
    private const string MeetingUrl = "https://zoom.us/j/987654321?pwd=TopSecretPass";
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Recall_create_posts_the_bot_with_the_stage_page_as_camera()
    {
        var handler = new StubHandler(HttpStatusCode.Created, """{"id":"bot-123","status_changes":[]}""");
        var transport = Recall(handler);
        var botId = Guid.CreateVersion7();

        var id = await transport.CreateBotAsync(
            new BotJoinRequest(botId, MeetingUrl, "Ava", new Uri("https://demo.test/stage/?meeting_bot_id=1"), false), default);

        Assert.Equal("bot-123", id);
        Assert.Equal("recall", transport.ProviderName);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://us-east-1.recall.ai/api/v1/bot/", request.Uri);
        Assert.Equal("Token test-key", request.Authorization);
        var body = JsonDocument.Parse(request.Body).RootElement;
        Assert.Equal(MeetingUrl, body.GetProperty("meeting_url").GetString());
        Assert.Equal("Ava", body.GetProperty("bot_name").GetString());
        var camera = body.GetProperty("output_media").GetProperty("camera");
        Assert.Equal("webpage", camera.GetProperty("kind").GetString());
        Assert.Equal("https://demo.test/stage/?meeting_bot_id=1", camera.GetProperty("config").GetProperty("url").GetString());
        Assert.Equal(botId.ToString(), body.GetProperty("metadata").GetProperty("meeting_bot_id").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.InsufficientStorage, null)]
    [InlineData(HttpStatusCode.BadRequest, null)]
    [InlineData(HttpStatusCode.Created, """{"status_changes":[]}""")]
    public async Task Recall_create_errors_carry_no_request_data(HttpStatusCode status, string? body)
    {
        var transport = Recall(new StubHandler(status, body ?? """{"detail":"bad"}"""));
        var error = await Assert.ThrowsAsync<MeetingTransportException>(() => transport.CreateBotAsync(
            new BotJoinRequest(Guid.Empty, MeetingUrl, "Ava", new Uri("https://demo.test/stage/"), false), default));
        Assert.DoesNotContain("TopSecretPass", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    public async Task Recall_leave_calls_leave_call_and_tolerates_a_bot_that_already_left(HttpStatusCode status, bool throws)
    {
        var handler = new StubHandler(status, "{}");
        var leave = Recall(handler).LeaveAsync("bot/1", default);
        if (throws)
        {
            await Assert.ThrowsAsync<MeetingTransportException>(() => leave);
        }
        else
        {
            await leave;
        }

        Assert.Equal("https://us-east-1.recall.ai/api/v1/bot/bot%2F1/leave_call/", Assert.Single(handler.Requests).Uri);
    }

    [Fact]
    public void Recall_region_must_be_a_region_name()
    {
        Assert.Equal(new Uri("https://eu-central-1.recall.ai/"), RecallMeetingTransport.BaseAddress("EU-central-1"));
        Assert.Equal(new Uri("https://us-east-1.recall.ai/"), RecallMeetingTransport.BaseAddress(null));
        Assert.Throws<InvalidOperationException>(() => RecallMeetingTransport.BaseAddress("evil.test/x"));
    }

    [Fact]
    public async Task Fake_transport_records_calls_and_can_fail()
    {
        var fake = new FakeMeetingTransport();
        var request = new BotJoinRequest(Guid.CreateVersion7(), MeetingUrl, "Ava", new Uri("https://demo.test/stage/"), true);
        var id = await fake.CreateBotAsync(request, default);
        await fake.LeaveAsync(id, default);
        Assert.Equal("fake", fake.ProviderName);
        Assert.Same(request, Assert.Single(fake.Joins));
        Assert.Equal(id, Assert.Single(fake.Leaves));
        fake.FailJoinsWith = new MeetingTransportException("down");
        await Assert.ThrowsAsync<MeetingTransportException>(() => fake.CreateBotAsync(request, default));
    }

    [Fact]
    public void Webhook_signature_accepts_a_signed_fresh_request_only()
    {
        var secret = "whsec_" + Convert.ToBase64String(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef"));
        var signature = new WebhookSignature(secret);
        var body = """{"event":"bot.done"}"""u8.ToArray();
        var ts = Now.ToUnixTimeSeconds();
        var valid = signature.Sign("msg_1", ts, body);
        var ts2 = ts.ToString(System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(WebhookCheck.Valid, signature.Verify("msg_1", ts2, valid, body, Now));
        Assert.Equal(WebhookCheck.Valid, signature.Verify("msg_1", ts2, "v1,AAAA " + valid, body, Now));
        Assert.Equal(WebhookCheck.BadSignature, signature.Verify("msg_2", ts2, valid, body, Now));
        Assert.Equal(WebhookCheck.BadSignature, signature.Verify("msg_1", ts2, valid, "{}"u8.ToArray(), Now));
        Assert.Equal(WebhookCheck.BadSignature, signature.Verify("msg_1", ts2, valid.Replace("v1,", "v2,", StringComparison.Ordinal), body, Now));
        Assert.Equal(WebhookCheck.Stale, signature.Verify("msg_1", ts2, valid, body, Now.AddMinutes(6)));
        Assert.Equal(WebhookCheck.Stale, signature.Verify("msg_1", ts2, valid, body, Now.AddMinutes(-6)));
        Assert.Equal(WebhookCheck.Malformed, signature.Verify(null, ts2, valid, body, Now));
        Assert.Equal(WebhookCheck.Malformed, signature.Verify("msg_1", "soon", valid, body, Now));
        Assert.Equal(WebhookCheck.Malformed, signature.Verify("msg_1", ts2, " ", body, Now));
        Assert.Equal(WebhookCheck.Valid, new WebhookSignature("plain-secret").Verify("m", ts2,
            new WebhookSignature("plain-secret").Sign("m", ts, body), body, Now));
    }

    [Fact]
    public async Task Memory_deduplicator_sees_each_event_once_until_forgotten_or_expired()
    {
        var clock = new ManualClock(Now);
        var dedup = new MemoryWebhookDeduplicator(clock);
        Assert.True(await dedup.TryBeginAsync("e1", default));
        Assert.False(await dedup.TryBeginAsync("e1", default));
        await dedup.ForgetAsync("e1", default);
        Assert.True(await dedup.TryBeginAsync("e1", default));
        clock.Now = Now.AddHours(25);
        Assert.True(await dedup.TryBeginAsync("e1", default));
    }

    [Fact]
    public async Task Meeting_urls_are_encrypted_with_keys_kept_in_the_secret_store()
    {
        var path = Path.Combine(Path.GetTempPath(), "da-dp-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using var store = new FileSecretStore(path);
            var first = Protector(store);
            var protectedUrl = first.Protect(MeetingUrl);

            Assert.DoesNotContain("TopSecretPass", Encoding.UTF8.GetString(protectedUrl), StringComparison.Ordinal);
            Assert.DoesNotContain("zoom.us", Encoding.Latin1.GetString(protectedUrl), StringComparison.Ordinal);
            var keys = await store.GetAsync(SecretStoreXmlRepository.DefaultRef, default);
            Assert.NotNull(keys);
            Assert.Contains("AES_256_GCM", string.Concat(keys!.Values), StringComparison.Ordinal);

            // A new process (new key ring loaded from the store) decrypts it.
            Assert.Equal(MeetingUrl, Protector(store).Unprotect(protectedUrl));
            Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => first.Unprotect([1, 2, 3]));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Rabbit_events_use_the_contract_routing_keys()
    {
        var publisher = new RecordingPublisher();
        var events = new RabbitMqMeetingEvents(publisher);
        var session = Guid.CreateVersion7();
        await events.PublishStateAsync(new MeetingBotStateChanged(Now, session, null, MeetingBotState.Joining, Guid.CreateVersion7(),
            Guid.CreateVersion7(), 1, Now, session, Guid.CreateVersion7(), MeetingBotState.In_call), default);
        await events.SendCommandAsync(session, new MeetingCommand(MeetingCommandBy.Api, MeetingCommandCommand.Pause, null,
            Guid.CreateVersion7(), 1, Now), default);

        Assert.Equal(("demo.sessions", "meeting.state", (TimeSpan?)null), publisher.Sent[0]);
        Assert.Equal(("demo.sessions", "meeting.command." + session, (TimeSpan?)TimeSpan.FromSeconds(30)), publisher.Sent[1]);
    }

    [Fact]
    public async Task Logging_fallbacks_complete()
    {
        var events = new LoggingMeetingEvents(NullLogger<LoggingMeetingEvents>.Instance);
        await events.PublishStateAsync(new MeetingBotStateChanged(Now, null, null, MeetingBotState.Joining, Guid.Empty,
            Guid.Empty, 1, Now, null, null, MeetingBotState.Left), default);
        await events.SendCommandAsync(Guid.Empty, new MeetingCommand(MeetingCommandBy.Api, MeetingCommandCommand.Leave, null,
            Guid.Empty, 1, Now), default);
        await new LoggingNotifier(NullLogger<LoggingNotifier>.Instance).NotifyAsync(
            new MeetingNotice(MeetingNotice.WaitingRoomTimeout, Guid.Empty, Guid.Empty, Guid.Empty, null, "zoom"), default);
    }

    private static MeetingUrlProtector Protector(ISecretStore store)
    {
        var services = new ServiceCollection();
        services.AddDataProtection().SetApplicationName("test")
            .UseCryptographicAlgorithms(new AuthenticatedEncryptorConfiguration
            {
                EncryptionAlgorithm = EncryptionAlgorithm.AES_256_GCM, ValidationAlgorithm = ValidationAlgorithm.HMACSHA256,
            });
        services.Configure<KeyManagementOptions>(o => o.XmlRepository = new SecretStoreXmlRepository(store));
        var provider = services.BuildServiceProvider();
        return new MeetingUrlProtector(provider.GetRequiredService<IDataProtectionProvider>());
    }

    private static RecallMeetingTransport Recall(StubHandler handler)
    {
        var http = new HttpClient(handler) { BaseAddress = RecallMeetingTransport.BaseAddress("us-east-1") };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Token", "test-key");
        return new RecallMeetingTransport(http);
    }

    private sealed record SeenRequest(HttpMethod Method, string Uri, string? Authorization, string Body);

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<SeenRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new SeenRequest(request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), content));
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class RecordingPublisher : IMessagePublisher
    {
        public List<(string Exchange, string RoutingKey, TimeSpan? Expiration)> Sent { get; } = [];

        public Task<bool> PublishAsync<T>(string exchange, string routingKey, T message, bool mandatory, TimeSpan? expiration,
            CancellationToken ct)
        {
            Sent.Add((exchange, routingKey, expiration));
            return Task.FromResult(true);
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
