extern alias postprocessing;
using DemoAgent.Shared.Email;

using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Seed;
using DemoAgent.IntegrationTests.Database;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using postprocessing::DemoAgent.PostProcessing;
using postprocessing::DemoAgent.PostProcessing.Briefs;
using postprocessing::DemoAgent.PostProcessing.Delivery;
using postprocessing::DemoAgent.PostProcessing.Llm;
using postprocessing::DemoAgent.PostProcessing.Messaging;
using postprocessing::DemoAgent.PostProcessing.Sessions;
using postprocessing::DemoAgent.PostProcessing.Transcripts;
using postprocessing::DemoAgent.PostProcessing.Metering;
using DemoAgent.Shared.Metering;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace DemoAgent.IntegrationTests.PostProcessing;

/// <summary>PostProcessing's reads and writes against the real schema, as the app role under RLS (task 1.11).</summary>
[Trait("Category", "Integration")]
public sealed class SessionDataStoreTests(TwoTenantsFixture fixture) : IClassFixture<TwoTenantsFixture>, IAsyncLifetime
{
    private NpgsqlDataSource? _app;

    private PostgresSessionDataStore Store => new(_app ?? throw new InvalidOperationException("Not initialised."));

    public Task InitializeAsync()
    {
        _app = NpgsqlDataSource.Create(fixture.Db.ConnectionFor(Roles.App));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>A completed copy of tenant B's seeded session, with a short conversation in session_events.</summary>
    private async Task<Guid> SessionWithConversationAsync()
    {
        var id = Guid.CreateVersion7();
        await fixture.Db.ScalarAsync<int>($"""
            INSERT INTO core.sessions
            SELECT (jsonb_populate_record(NULL::core.sessions, to_jsonb(s) || jsonb_build_object('id', '{id}', 'link_token_id', NULL,
              'status', 'completed', 'duration_s', 600, 'ended_at', now(), 'transcript_ref', 'tenants/{fixture.TenantB}/sessions/{id}/transcript.json'))).*
            FROM core.sessions s WHERE s.id = '{fixture.SessionB}' RETURNING 1
            """);
        await fixture.Db.ScalarAsync<int>($$"""
            INSERT INTO core.session_events (id, tenant_id, session_id, turn_id, ts, type, actor, payload) VALUES
              ('{{Guid.CreateVersion7()}}', '{{fixture.TenantB}}', '{{id}}', 't_1', now() - interval '50 seconds', 'utterance.final', 'agent', '{"text":"Hi, I am Max."}'),
              ('{{Guid.CreateVersion7()}}', '{{fixture.TenantB}}', '{{id}}', 't_2', now() - interval '40 seconds', 'utterance.final', 'visitor', '{"text":"What does it cost for 40 seats?"}'),
              ('{{Guid.CreateVersion7()}}', '{{fixture.TenantB}}', '{{id}}', 't_2', now() - interval '39 seconds', 'qualification.recorded', 'agent', '{"field":"timeline","value":"next month"}'),
              ('{{Guid.CreateVersion7()}}', '{{fixture.TenantB}}', '{{id}}', 't_3', now() - interval '20 seconds', 'utterance.final', 'visitor', '{"text":"Great, book a call."}'),
              ('{{Guid.CreateVersion7()}}', '{{fixture.TenantB}}', '{{id}}', 't_3', now() - interval '10 seconds', 'booking.made', 'agent', '{}')
            RETURNING 1
            """);
        return id;
    }

    [Fact]
    public async Task Load_reads_the_session_with_its_events_only_under_its_own_tenant()
    {
        var id = await SessionWithConversationAsync();
        var session = await Store.LoadAsync(fixture.TenantB, id, default);

        Assert.NotNull(session);
        Assert.Equal(("Other", "Other App", "Max", "link"), (session.TenantName, session.AppName, session.PersonaName, session.Channel));
        Assert.Equal("v@buyer.test", session.Visitor?.Email);
        Assert.Equal(600, session.DurationSeconds);
        Assert.Equal(["utterance.final", "utterance.final", "qualification.recorded", "utterance.final", "booking.made"],
            session.Events.Select(e => e.Type));
        Assert.Equal("What does it cost for 40 seats?", session.Events[1].Text("text"));

        Assert.Null(await Store.LoadAsync(DevSeeder.InternalTenantId, id, default));
        Assert.Null(await Store.LoadAsync(fixture.TenantB, Guid.CreateVersion7(), default));
    }

    [Fact]
    public async Task A_brief_is_stored_once_and_never_under_another_tenant()
    {
        var id = await SessionWithConversationAsync();
        var brief = new StoredBrief(Guid.CreateVersion7(), id, """{"summary":"s"}""", LeadScore.Hot, "fake/m", BriefPrompt.PromptVersion);

        Assert.Null(await Store.FindBriefAsync(fixture.TenantB, id, default));
        Assert.True(await Store.InsertBriefAsync(fixture.TenantB, brief, default));
        Assert.False(await Store.InsertBriefAsync(fixture.TenantB, brief with { BriefId = Guid.CreateVersion7() }, default));
        var found = await Store.FindBriefAsync(fixture.TenantB, id, default);
        Assert.Equal((brief.BriefId, LeadScore.Hot, "fake/m"), (found!.BriefId, found.LeadScore, found.Model));
        Assert.Null(await Store.FindBriefAsync(DevSeeder.InternalTenantId, id, default));

        var other = await SessionWithConversationAsync();
        await Assert.ThrowsAnyAsync<PostgresException>(() =>
            Store.InsertBriefAsync(DevSeeder.InternalTenantId, brief with { BriefId = Guid.CreateVersion7(), SessionId = other }, default));
    }

    [Fact]
    public async Task Delivery_targets_come_from_connected_integrations()
    {
        await fixture.Db.ScalarAsync<int>($$"""
            INSERT INTO core.integrations (id, tenant_id, type, config, secret_ref, status) VALUES
              ('{{Guid.CreateVersion7()}}', '{{fixture.TenantB}}', 'email', '{"to":["sales@other.test","bad address","Name <x@y.test>"]}', NULL, 'connected'),
              ('{{Guid.CreateVersion7()}}', '{{fixture.TenantB}}', 'email', '{"to":["off@other.test"]}', NULL, 'disconnected'),
              ('{{Guid.CreateVersion7()}}', '{{fixture.TenantB}}', 'slack', '{}', 'tenant/{{fixture.TenantB}}/integration/slack', 'connected'),
              ('{{Guid.CreateVersion7()}}', '{{fixture.TenantB}}', 'hubspot', '{}', 'tenant/{{fixture.TenantB}}/integration/hubspot', 'connected')
            RETURNING 1
            """);
        var targets = await Store.DeliveryTargetsAsync(fixture.TenantB, default);
        Assert.Equal(["sales@other.test"], targets.EmailRecipients);
        Assert.Equal([$"tenant/{fixture.TenantB}/integration/slack"], targets.SlackSecretRefs);
        Assert.Equal([Crm_targets.Hubspot], targets.CrmTargets);
        Assert.Empty((await Store.DeliveryTargetsAsync(DevSeeder.InternalTenantId, default)).SlackSecretRefs);
    }

    [Fact]
    public async Task The_handler_turns_a_completed_session_into_a_stored_brief()
    {
        var id = await SessionWithConversationAsync();
        var schema = new BriefSchema();
        var options = MsOptions.Create(new PostProcessingOptions { SettleSeconds = 0, AdminConsoleUrl = "https://console.test" });
        var llm = new ScriptedLlm("""
            {"buyer":{"name":null},"summary":"The buyer asked about cost for 40 seats and booked a call.","use_case":"Unknown",
             "questions":[{"text":"What does it cost for 40 seats?","answered":false}],"lead_score":"hot",
             "lead_score_reasons":["Booked a call"],"language":"en"}
            """);
        var publisher = new CapturingPublisher();
        await using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var metrics = new PostProcessingMetrics(services.GetRequiredService<IMeterFactory>());
        var handler = new SessionCompletedHandler(Store,
            new BriefService(new TranscriptSource(new FileObjectStore(Path.GetTempPath()), NullLogger<TranscriptSource>.Instance),
                new BriefGenerator(llm, schema, NullLogger<BriefGenerator>.Instance), schema, options, TimeProvider.System,
                NullLogger<BriefService>.Instance),
            new BriefDelivery(new NoEmail(), new NoSlack(), new FileSecretStore(Path.Combine(Path.GetTempPath(), "none.json")), metrics,
                NullLogger<BriefDelivery>.Instance),
            new UsageMeter(new PostgresUsageStore(_app ?? throw new InvalidOperationException("Not initialised.")), new NoEmail(), new PlanAllowances(null), metrics, options, TimeProvider.System,
                NullLogger<UsageMeter>.Instance),
            publisher, metrics, options, TimeProvider.System, NullLogger<SessionCompletedHandler>.Instance);

        var completed = new SessionCompleted(null, id, 0.1, EndReason.Buyer_done, DateTimeOffset.UtcNow, Guid.CreateVersion7(), null, null,
            null, 1, DateTimeOffset.UtcNow, id, fixture.TenantB, null, new Usage(600, 1, 1, 0, 0, 1, 1, 1));
        await handler.HandleAsync(completed, default);
        await handler.HandleAsync(completed, default);

        Assert.Equal(1, await fixture.Db.ScalarAsync<long>($"SELECT count(*) FROM core.briefs WHERE session_id = '{id}'"));
        Assert.Equal("hot", await fixture.Db.ScalarAsync<string>($"SELECT lead_score FROM core.briefs WHERE session_id = '{id}'"));
        var body = JsonNode.Parse((await fixture.Db.ScalarAsync<string>($"SELECT body::text FROM core.briefs WHERE session_id = '{id}'"))!)!;
        Assert.Equal("v***@buyer.test", body["buyer"]!["email_masked"]!.GetValue<string>());
        Assert.Equal("next month", body["qualification"]!["timeline"]!.GetValue<string>());
        Assert.Empty(await schema.ValidateBriefAsync(body.ToJsonString()));
        Assert.Equal(2, publisher.Count);
        Assert.Single(llm.Calls);
        // Metered once (600 s = 10 min) although the completion was handled twice.
        Assert.NotNull(await fixture.Db.ScalarAsync<DateTime?>($"SELECT metered_at FROM core.sessions WHERE id = '{id}'"));
    }

    private sealed class ScriptedLlm(string answer) : ILlmClient
    {
        public List<int> Calls { get; } = [];

        public string Model => "fake/brief-model";

        public Task<string> CompleteJsonAsync(IReadOnlyList<LlmMessage> messages, CancellationToken ct)
        {
            Calls.Add(messages.Count);
            return Task.FromResult(answer);
        }
    }

    private sealed class CapturingPublisher : IMessagePublisher
    {
        public int Count { get; private set; }

        public Task<bool> PublishAsync<T>(string exchange, string routingKey, T message, bool mandatory, TimeSpan? expiration, CancellationToken ct)
        {
            Count++;
            return Task.FromResult(true);
        }
    }

    private sealed class NoEmail : IEmailSender
    {
        public bool Enabled => false;

        public Task SendAsync(EmailMessage message, CancellationToken ct) => throw new InvalidOperationException("no email in tests");
    }

    private sealed class NoSlack : ISlackNotifier
    {
        public Task PostAsync(string webhookUrl, string payloadJson, CancellationToken ct) => throw new InvalidOperationException("no slack in tests");
    }
}
