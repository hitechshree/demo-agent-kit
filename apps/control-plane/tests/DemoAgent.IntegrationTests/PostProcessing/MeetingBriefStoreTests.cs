extern alias postprocessing;
using DemoAgent.Shared.Email;

using System.Text.Json.Nodes;
using DemoAgent.Core.Api.Seed;
using DemoAgent.IntegrationTests.Database;
using DemoAgent.Shared.Contracts;
using Npgsql;
using postprocessing::DemoAgent.PostProcessing;
using postprocessing::DemoAgent.PostProcessing.Briefs;
using postprocessing::DemoAgent.PostProcessing.Messaging;
using postprocessing::DemoAgent.PostProcessing.Sessions;
using postprocessing::DemoAgent.PostProcessing.Transcripts;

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
        Assert.Equal(BriefPrompt.VersionTag(BriefPrompt.MeetingVersion), await fixture.Db.ScalarAsync<string>($"SELECT prompt_version FROM core.briefs WHERE session_id = '{id}'"));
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
        var pipeline = Pipeline("""
            {"buyer":{"name":"Dana Buyer"},"summary":"Dana asked about billing before the host removed the agent.","use_case":"Unknown",
             "lead_score":"warm","lead_score_reasons":["Asked about billing"],"language":"en"}
            """);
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

    private (MeetingEndedHandler Handler, MeetingBriefRig.CapturingPublisher Publisher, MeetingBriefRig.ScriptedLlm Llm) Handler()
    {
        var rig = new MeetingBriefRig(_app ?? throw new InvalidOperationException("Not initialised."));
        return (rig.MeetingEnded(), rig.Publisher, rig.Llm);
    }

    private SessionCompletedHandler Pipeline(string modelAnswer) =>
        new MeetingBriefRig(_app ?? throw new InvalidOperationException("Not initialised."), modelAnswer).Pipeline();
}
