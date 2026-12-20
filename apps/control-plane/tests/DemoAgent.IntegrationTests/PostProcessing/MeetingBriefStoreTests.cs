extern alias postprocessing;

using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Seed;
using DemoAgent.IntegrationTests.Database;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Metering;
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
using postprocessing::DemoAgent.PostProcessing.Metering;
using postprocessing::DemoAgent.PostProcessing.Sessions;
using postprocessing::DemoAgent.PostProcessing.Transcripts;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace DemoAgent.IntegrationTests.PostProcessing;

/// <summary>Meeting briefs against the real schema, as the app role under RLS (task 2.6, ADR 0035).</summary>
[Trait("Category", "Integration")]
public sealed class MeetingBriefStoreTests(TwoTenantsFixture fixture) : IClassFixture<TwoTenantsFixture>, IAsyncLifetime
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

    /// <summary>A meeting copy of tenant B's seeded session with a bot row and participants.</summary>
    private async Task<Guid> MeetingSessionAsync(string sessionStatus, bool withWorker, string botStatus, string leaveReason, bool admitted,
        bool withSpeech)
    {
        var id = Guid.CreateVersion7();
        var b = fixture.TenantB;
        await fixture.Db.ScalarAsync<int>($"""
            INSERT INTO core.sessions
            SELECT (jsonb_populate_record(NULL::core.sessions, to_jsonb(s) || jsonb_build_object('id', '{id}', 'link_token_id', NULL,
              'visitor_id', NULL, 'channel', 'meeting', 'status', '{sessionStatus}', 'worker_id', {(withWorker ? "'w-1'" : "NULL")},
              'ended_at', now(), 'duration_s', 600))).*
            FROM core.sessions s WHERE s.id = '{fixture.SessionB}' RETURNING 1
            """);
        await fixture.Db.ScalarAsync<int>($"""
            INSERT INTO meetings.meeting_bots (id, tenant_id, session_id, platform, provider, provider_bot_id, bot_name, status,
              admitted_at, left_at, leave_reason)
            VALUES ('{Guid.CreateVersion7()}', '{b}', '{id}', 'teams', 'fake', '{Guid.CreateVersion7()}', 'Max', '{botStatus}',
              {(admitted ? "now() - interval '10 minutes'" : "NULL")}, now(), '{leaveReason}')
            RETURNING 1
            """);
        await fixture.Db.ScalarAsync<int>($"""
            INSERT INTO meetings.participants (id, tenant_id, session_id, provider_participant_id, display_name, email, is_host,
              first_seen_at, talk_time_s)
            VALUES ('{Guid.CreateVersion7()}', '{b}', '{id}', 'p-1', 'Dana Buyer', 'dana.buyer@buyer.test', false, now(), 0),
                   ('{Guid.CreateVersion7()}', '{b}', '{id}', 'p-2', 'Sam Seller', 'sam@seller.test', true, now(), 120)
            RETURNING 1
            """);
        if (withSpeech)
        {
            await fixture.Db.ScalarAsync<int>($$"""
                INSERT INTO core.session_events (id, tenant_id, session_id, turn_id, ts, type, actor, payload) VALUES
                  ('{{Guid.CreateVersion7()}}', '{{b}}', '{{id}}', 't_1', now() - interval '50 seconds', 'utterance.final', 'participant',
                   '{"text":"Max, show the dashboard","speaker_name":"Sam Seller","participant_id":"p-2"}'),
                  ('{{Guid.CreateVersion7()}}', '{{b}}', '{{id}}', 't_2', now() - interval '40 seconds', 'utterance.final', 'participant',
                   '{"text":"How does billing work?","speaker_name":"Dana Buyer","participant_id":"p-1","duration_ms":2500}')
                RETURNING 1
                """);
        }

        return id;
    }

    [Fact]
    public async Task Load_reads_the_bot_and_participants_only_under_the_sessions_tenant()
    {
        var id = await MeetingSessionAsync("completed", true, "left", "bot_kicked_from_call", true, true);
        var session = await Store.LoadAsync(fixture.TenantB, id, default);

        Assert.NotNull(session);
        Assert.True(session.IsMeeting);
        Assert.True(session.WorkerAssigned);
        Assert.Equal("completed", session.Status);
        var meeting = session.Meeting!;
        Assert.Equal(("teams", "Max", "left", "bot_kicked_from_call"), (meeting.Platform, meeting.BotName, meeting.Status, meeting.LeaveReason));
        Assert.NotNull(meeting.AdmittedAt);
        Assert.Equal(["Dana Buyer", "Sam Seller"], meeting.Participants.Select(p => p.DisplayName).Order());
        Assert.Equal("p-1", TranscriptSource.FromEvents(session.Events)[1].ParticipantId);
        Assert.Equal(2500, TranscriptSource.FromEvents(session.Events)[1].DurationMs);
        Assert.Null(await Store.LoadAsync(DevSeeder.InternalTenantId, id, default));

        var widget = await Store.LoadAsync(fixture.TenantB, fixture.SessionB, default);
        Assert.Null(widget!.Meeting);
    }

    [Fact]
    public async Task A_lobby_timeout_without_a_worker_becomes_a_stored_meeting_brief()
    {
        var id = await MeetingSessionAsync("failed", false, "left", "waiting_room_timeout", false, false);
        var (handler, publisher, llm) = Handler();

        MeetingBotStateChanged Message(Guid tenant) => new(DateTimeOffset.UtcNow, id, "waiting_room_timeout", MeetingBotState.Waiting_room,
            Guid.CreateVersion7(), Guid.CreateVersion7(), 1, DateTimeOffset.UtcNow, id, tenant, MeetingBotState.Left);
        await handler.HandleAsync(Message(fixture.TenantB), default);
        await handler.HandleAsync(Message(DevSeeder.InternalTenantId), default);
        await handler.HandleAsync(Message(fixture.TenantB), default);

        Assert.Equal(1, await fixture.Db.ScalarAsync<long>($"SELECT count(*) FROM core.briefs WHERE session_id = '{id}'"));
        Assert.Equal("brief@v2", await fixture.Db.ScalarAsync<string>($"SELECT prompt_version FROM core.briefs WHERE session_id = '{id}'"));
        var json = (await fixture.Db.ScalarAsync<string>($"SELECT body::text FROM core.briefs WHERE session_id = '{id}'"))!;
        var body = JsonNode.Parse(json)!;
        Assert.Equal("waiting_room_timeout", body["meeting"]!["outcome"]!.GetValue<string>());
        Assert.Equal("teams", body["meeting"]!["platform"]!.GetValue<string>());
        Assert.StartsWith("The agent waited in the Teams meeting's waiting room", body["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        var people = body["buyer"]!["participants"]!.AsArray();
        Assert.Equal(["Sam Seller", "Dana Buyer"], people.Select(p => p!["name"]!.GetValue<string>()));
        Assert.Equal("d***@buyer.test", people[1]!["email_masked"]!.GetValue<string>());
        Assert.DoesNotContain("dana.buyer@buyer.test", json, StringComparison.Ordinal);
        Assert.Empty(await new BriefSchema().ValidateBriefAsync(json));
        Assert.Empty(llm.Calls);
        Assert.Equal(2, publisher.Count);
    }

    [Fact]
    public async Task A_worker_run_meeting_gets_participants_talk_time_and_questions_from_its_completion()
    {
        var id = await MeetingSessionAsync("completed", true, "left", "bot_kicked_from_call", true, true);
        var pipeline = Pipeline(new ScriptedLlm("""
            {"buyer":{"name":"Dana Buyer"},"summary":"Dana asked about billing before the host removed the agent.","use_case":"Unknown",
             "lead_score":"warm","lead_score_reasons":["Asked about billing"],"language":"en"}
            """), new CapturingPublisher());
        var completed = new SessionCompleted(null, id, 0.1, EndReason.Removed_from_meeting, DateTimeOffset.UtcNow, Guid.CreateVersion7(), null,
            null, null, 1, DateTimeOffset.UtcNow, id, fixture.TenantB, null, new Usage(600, 1, 1, 10, 0, 1, 1, 1));
        await pipeline.HandleAsync(completed, default);

        var body = JsonNode.Parse((await fixture.Db.ScalarAsync<string>($"SELECT body::text FROM core.briefs WHERE session_id = '{id}'"))!)!;
        Assert.Equal("removed_by_host", body["meeting"]!["outcome"]!.GetValue<string>());
        var dana = body["buyer"]!["participants"]!.AsArray().Single(p => p!["name"]!.GetValue<string>() == "Dana Buyer")!;
        Assert.Equal((3, 1), (dana["talk_time_s"]!.GetValue<int>(), dana["turns"]!.GetValue<int>()));
        Assert.Equal(["How does billing work?"], dana["questions"]!.AsArray().Select(q => q!.GetValue<string>()));
        var sam = body["buyer"]!["participants"]!.AsArray().Single(p => p!["name"]!.GetValue<string>() == "Sam Seller")!;
        Assert.Equal((120, true), (sam["talk_time_s"]!.GetValue<int>(), sam["is_host"]!.GetValue<bool>()));
    }

    private (MeetingEndedHandler Handler, CapturingPublisher Publisher, ScriptedLlm Llm) Handler()
    {
        var llm = new ScriptedLlm("{}");
        var publisher = new CapturingPublisher();
        var options = MsOptions.Create(new PostProcessingOptions { SettleSeconds = 0, AdminConsoleUrl = "https://console.test" });
        return (new MeetingEndedHandler(Store, Pipeline(llm, publisher), options, TimeProvider.System, NullLogger<MeetingEndedHandler>.Instance),
            publisher, llm);
    }

    private SessionCompletedHandler Pipeline(ILlmClient llm, IMessagePublisher publisher)
    {
        var schema = new BriefSchema();
        var options = MsOptions.Create(new PostProcessingOptions { SettleSeconds = 0, AdminConsoleUrl = "https://console.test" });
        var metrics = new PostProcessingMetrics(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>());
        return new SessionCompletedHandler(Store,
            new BriefService(new TranscriptSource(new FileObjectStore(Path.GetTempPath()), NullLogger<TranscriptSource>.Instance),
                new BriefGenerator(llm, schema, NullLogger<BriefGenerator>.Instance), schema, options, TimeProvider.System,
                NullLogger<BriefService>.Instance),
            new BriefDelivery(new NoEmail(), new NoSlack(), new FileSecretStore(Path.Combine(Path.GetTempPath(), "none.json")), metrics,
                NullLogger<BriefDelivery>.Instance),
            new UsageMeter(new PostgresUsageStore(_app ?? throw new InvalidOperationException("Not initialised.")), new NoEmail(),
                new PlanAllowances(null), metrics, options, TimeProvider.System, NullLogger<UsageMeter>.Instance),
            publisher, metrics, options, TimeProvider.System, NullLogger<SessionCompletedHandler>.Instance);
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
