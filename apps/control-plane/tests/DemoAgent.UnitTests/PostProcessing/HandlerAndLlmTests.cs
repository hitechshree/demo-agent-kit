extern alias postprocessing;
using DemoAgent.Shared.Email;

using System.Net;
using System.Text.Json;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Storage;
using DemoAgent.UnitTests.Orchestrator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using postprocessing::DemoAgent.PostProcessing;
using postprocessing::DemoAgent.PostProcessing.Briefs;
using postprocessing::DemoAgent.PostProcessing.Delivery;
using postprocessing::DemoAgent.PostProcessing.Llm;
using postprocessing::DemoAgent.PostProcessing.Messaging;
using postprocessing::DemoAgent.PostProcessing.Sessions;
using postprocessing::DemoAgent.PostProcessing.Transcripts;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace DemoAgent.UnitTests.PostProcessing;

public sealed class HandlerAndLlmTests
{
    private sealed record Rig(SessionCompletedHandler Handler, FakeSessionDataStore Store, FakePublisher Publisher, FakeEmailSender Email,
        FakeSlackNotifier Slack, FakeLlm Llm, FakeUsageStore Usage);

    private static Rig Build(FakeLlm llm)
    {
        var store = new FakeSessionDataStore();
        var publisher = new FakePublisher();
        var email = new FakeEmailSender();
        var slack = new FakeSlackNotifier();
        var secrets = new MemorySecretStore();
        secrets.Values["slack/ref"] = new Dictionary<string, string> { ["webhook_url"] = "https://hooks.slack.com/services/T/B/x" };
        var options = MsOptions.Create(new PostProcessingOptions { SettleSeconds = 0, AdminConsoleUrl = "https://console.test" });
        var schema = new BriefSchema();
        var briefs = new BriefService(new TranscriptSource(new FileObjectStore(Path.GetTempPath()), NullLogger<TranscriptSource>.Instance),
            new BriefGenerator(llm, schema, NullLogger<BriefGenerator>.Instance), schema, options, TimeProvider.System,
            NullLogger<BriefService>.Instance);
        var metrics = DeliveryTests.Metrics();
        var delivery = new BriefDelivery(email, slack, secrets, metrics, NullLogger<BriefDelivery>.Instance);
        var usage = new FakeUsageStore();
        var handler = new SessionCompletedHandler(store, briefs, delivery, UsageMeterTests.Meter(usage, email), publisher, metrics, options,
            TimeProvider.System, NullLogger<SessionCompletedHandler>.Instance);
        return new Rig(handler, store, publisher, email, slack, llm, usage);
    }

    [Fact]
    public async Task A_completed_session_gets_a_stored_delivered_and_announced_brief()
    {
        var rig = Build(new FakeLlm(PpData.ModelBrief().ToJsonString()));
        var session = PpData.Session(PpData.Conversation());
        rig.Store.Sessions[(session.TenantId, session.SessionId)] = session;
        rig.Store.Targets = new DeliveryTargets(["sales@acme.test"], ["slack/ref"], [Crm_targets.Hubspot]);
        rig.Usage.EndedSessions[session.SessionId] = 15;

        await rig.Handler.HandleAsync(PpData.Completed(session), default);

        Assert.Equal([session.SessionId], rig.Usage.Metered);

        var stored = Assert.Single(rig.Store.Briefs.Values);
        Assert.Equal(LeadScore.Hot, stored.LeadScore);
        Assert.Single(rig.Email.Sent);
        Assert.Single(rig.Slack.Posted);
        var (exchange, key, message, mandatory, _) = Assert.Single(rig.Publisher.Sent);
        Assert.Equal(("demo.sessions", "brief.ready", false), (exchange, key, mandatory));
        var ready = Assert.IsType<BriefReady>(message);
        Assert.Equal((stored.BriefId, session.SessionId, session.TenantId, session.Visitor!.Id),
            (ready.BriefId, ready.SessionId, ready.TenantId, ready.VisitorId));
        Assert.Equal([Crm_targets.Hubspot], ready.CrmTargets);
        Assert.DoesNotContain("priya.s@acme.com", stored.BodyJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_redelivered_completion_only_republishes()
    {
        var rig = Build(new FakeLlm());
        var session = PpData.Session(PpData.Conversation());
        rig.Store.Sessions[(session.TenantId, session.SessionId)] = session;
        rig.Store.Briefs[session.SessionId] = new StoredBrief(Guid.CreateVersion7(), session.SessionId, "{}", LeadScore.Warm, "m", "brief@v1");
        rig.Store.Targets = new DeliveryTargets(["sales@acme.test"], [], []);

        await rig.Handler.HandleAsync(PpData.Completed(session), default);

        Assert.Empty(rig.Llm.Calls);
        Assert.Empty(rig.Email.Sent);
        Assert.Equal(1, rig.Usage.MeterCalls);
        Assert.Equal(LeadScore.Warm, Assert.IsType<BriefReady>(Assert.Single(rig.Publisher.Sent).Message).LeadScore);
    }

    [Fact]
    public async Task Unknown_or_foreign_sessions_and_empty_ids_are_ignored()
    {
        var rig = Build(new FakeLlm());
        var session = PpData.Session(PpData.Conversation());
        rig.Store.Sessions[(session.TenantId, session.SessionId)] = session;
        var foreign = PpData.Session(PpData.Conversation(), tenant: Guid.CreateVersion7(), session: session.SessionId);

        await rig.Handler.HandleAsync(PpData.Completed(foreign), default);
        await rig.Handler.HandleAsync(PpData.Completed(PpData.Session([], tenant: Guid.Empty)), default);

        Assert.Empty(rig.Store.Briefs);
        Assert.Empty(rig.Publisher.Sent);
    }

    [Fact]
    public async Task A_brief_stored_concurrently_is_not_delivered_twice()
    {
        var rig = Build(new FakeLlm(PpData.ModelBrief().ToJsonString()));
        var session = PpData.Session(PpData.Conversation());
        var racing = new RacingStore(rig.Store);
        rig.Store.Sessions[(session.TenantId, session.SessionId)] = session;
        var options = MsOptions.Create(new PostProcessingOptions { SettleSeconds = 0 });
        var schema = new BriefSchema();
        var briefs = new BriefService(new TranscriptSource(new FileObjectStore(Path.GetTempPath()), NullLogger<TranscriptSource>.Instance),
            new BriefGenerator(rig.Llm, schema, NullLogger<BriefGenerator>.Instance), schema, options, TimeProvider.System,
            NullLogger<BriefService>.Instance);
        var handler = new SessionCompletedHandler(racing, briefs,
            new BriefDelivery(rig.Email, rig.Slack, new MemorySecretStore(), DeliveryTests.Metrics(), NullLogger<BriefDelivery>.Instance),
            UsageMeterTests.Meter(rig.Usage, rig.Email), rig.Publisher, DeliveryTests.Metrics(), options, TimeProvider.System, NullLogger<SessionCompletedHandler>.Instance);

        await handler.HandleAsync(PpData.Completed(session), default);
        Assert.Empty(rig.Publisher.Sent);
    }

    private sealed class RacingStore(FakeSessionDataStore inner) : ISessionDataStore
    {
        public Task<SessionContext?> LoadAsync(Guid tenantId, Guid sessionId, CancellationToken ct) => inner.LoadAsync(tenantId, sessionId, ct);

        public Task<StoredBrief?> FindBriefAsync(Guid tenantId, Guid sessionId, CancellationToken ct) => Task.FromResult<StoredBrief?>(null);

        public Task<bool> InsertBriefAsync(Guid tenantId, StoredBrief brief, CancellationToken ct) => Task.FromResult(false);

        public Task<DeliveryTargets> DeliveryTargetsAsync(Guid tenantId, CancellationToken ct) => inner.DeliveryTargetsAsync(tenantId, ct);
    }

    [Fact]
    public async Task Llm_client_calls_chat_completions_in_json_mode_and_strips_reasoning()
    {
        var answer = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = "<think>hmm</think>\n{\"a\":1}" } } } });
        var handler = new RecordingHandler(HttpStatusCode.OK, answer);
        var endpoint = LlmEndpoint.FromSettings("openai/gpt-test", "http://ollama:11434", "sk-test-key");
        var client = new OpenAiCompatibleLlmClient(new HttpClient(handler), endpoint);

        Assert.Equal("{\"a\":1}", await client.CompleteJsonAsync([new LlmMessage("user", "hi")], default));
        var request = handler.Requests.Single();
        Assert.Equal("https://api.openai.com/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        using var body = JsonDocument.Parse(handler.Bodies.Single());
        Assert.Equal("gpt-test", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("json_object", body.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Equal("openai/gpt-test", client.Model);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, "{\"choices\":[]}")]
    [InlineData(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"  \"}}]}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    public async Task Llm_client_failures_become_llm_exceptions(HttpStatusCode status, string body)
    {
        var endpoint = LlmEndpoint.FromSettings("ollama/qwen3:8b", "http://ollama:11434/", null);
        var client = new OpenAiCompatibleLlmClient(new HttpClient(new RecordingHandler(status, body)), endpoint);
        await Assert.ThrowsAsync<LlmException>(() => client.CompleteJsonAsync([new LlmMessage("user", "hi")], default));
    }

    [Fact]
    public async Task Llm_client_transport_errors_become_llm_exceptions()
    {
        var endpoint = LlmEndpoint.FromSettings("ollama/qwen3:8b", "http://127.0.0.1:9", null);
        var client = new OpenAiCompatibleLlmClient(new HttpClient { Timeout = TimeSpan.FromSeconds(5) }, endpoint);
        await Assert.ThrowsAsync<LlmException>(() => client.CompleteJsonAsync([new LlmMessage("user", "hi")], default));
    }

    [Fact]
    public void Llm_endpoints_map_providers()
    {
        var ollama = LlmEndpoint.FromSettings("ollama/qwen3:8b", "http://127.0.0.1:11434/", null);
        Assert.Equal(("http://127.0.0.1:11434/v1/", "qwen3:8b", null), (ollama.BaseUrl.ToString(), ollama.ModelId, ollama.ApiKey));
        Assert.Throws<InvalidOperationException>(() => LlmEndpoint.FromSettings("openai/gpt", "x", ""));
        Assert.Throws<InvalidOperationException>(() => LlmEndpoint.FromSettings("anthropic/claude", "x", null));
        Assert.Throws<InvalidOperationException>(() => LlmEndpoint.FromSettings("no-slash", "x", null));
        Assert.Equal("{}", OpenAiCompatibleLlmClient.StripReasoning(" {} "));
    }

    [Fact]
    public async Task Setup_requires_its_settings_and_builds_the_service_graph()
    {
        Assert.Throws<InvalidOperationException>(() => PostProcessingSetup.RequireSettings(new PostProcessingOptions(), true));
        var good = new PostProcessingOptions { AppConnection = "Host=x", RabbitMqUrl = "amqp://u:p@x:5672/" };
        PostProcessingSetup.RequireSettings(good, true);
        Assert.Throws<InvalidOperationException>(() => PostProcessingSetup.RequireSettings(new PostProcessingOptions
        {
            AppConnection = "Host=x", RabbitMqUrl = "amqp://x", LlmTimeoutSeconds = 1,
        }, true));
        Assert.Throws<InvalidOperationException>(() => PostProcessingSetup.RequireSettings(new PostProcessingOptions
        {
            AppConnection = "Host=x", RabbitMqUrl = "amqp://x", SettleSeconds = 99,
        }, true));
        Assert.Throws<InvalidOperationException>(() => PostProcessingSetup.RequireSettings(good, false));

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DEPLOYMENT_ENVIRONMENT"] = "test", ["POSTGRES_CONNECTION"] = "Host=127.0.0.1;Database=x", ["RABBITMQ_URL"] = "amqp://u:p@127.0.0.1:5672/",
            ["SMTP_URL"] = "smtp://127.0.0.1:1025",
        }).Build();
        var services = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(configuration);
        services.AddPostProcessing(configuration);
        await using var provider = services.BuildServiceProvider();
        Assert.IsType<OpenAiCompatibleLlmClient>(provider.GetRequiredService<ILlmClient>());
        Assert.True(provider.GetRequiredService<IEmailSender>().Enabled);
        Assert.IsType<SlackWebhookNotifier>(provider.GetRequiredService<ISlackNotifier>());
        Assert.NotNull(provider.GetRequiredService<BriefService>());
        await using var scope = provider.CreateAsyncScope();
        Assert.IsType<SessionCompletedHandler>(scope.ServiceProvider
            .GetRequiredService<DemoAgent.Shared.Messaging.IMessageHandler<SessionCompleted>>());
    }
}
