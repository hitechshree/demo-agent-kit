extern alias postprocessing;

using System.Text.Json.Nodes;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Storage;
using DemoAgent.UnitTests.Orchestrator;
using Microsoft.Extensions.Logging.Abstractions;
using postprocessing::DemoAgent.PostProcessing;
using postprocessing::DemoAgent.PostProcessing.Briefs;
using postprocessing::DemoAgent.PostProcessing.Delivery;
using postprocessing::DemoAgent.PostProcessing.Llm;
using postprocessing::DemoAgent.PostProcessing.Meetings;
using postprocessing::DemoAgent.PostProcessing.Messaging;
using postprocessing::DemoAgent.PostProcessing.Sessions;
using postprocessing::DemoAgent.PostProcessing.Transcripts;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace DemoAgent.UnitTests.PostProcessing;

public sealed class MeetingBriefTests
{
    private static readonly BriefSchema Schema = new();

    internal static MeetingFacts Facts(string status = "left", string? reason = "api_leave", bool admitted = true) =>
        new("zoom", "Ava", status, reason, admitted ? PpData.Start : null, admitted ? PpData.Start.AddMinutes(12) : PpData.Start.AddMinutes(10),
        [
            new("p-1", "Priya Shah", "priya.shah@acme.com", false, 0),
            new("p-2", "Rahul Rep", "rahul@seller.test", true, 60),
            new("p-bot", "Ava", null, false, 0),
        ]);

    internal static IReadOnlyList<StoredEvent> MeetingTalk() =>
    [
        PpData.Event(1, "utterance.final", "participant", new { text = "Ava, please show the sales reports.", speaker_name = "Rahul Rep", participant_id = "p-2" }),
        PpData.Event(3, "utterance.final", "agent", new { text = "Here are the sales reports." }),
        PpData.Event(9, "utterance.final", "participant",
            new { text = "What is the pricing for 25 seats? Reach me at priya.shah@acme.com", speaker_name = "Priya Shah", participant_id = "p-1", duration_ms = 4200 }),
        PpData.Event(15, "utterance.final", "participant", new { text = "can it export to Excel", speaker_name = "Priya Shah", participant_id = "p-1", duration_ms = 1800 }),
    ];

    internal static SessionContext MeetingSession(IReadOnlyList<StoredEvent> events, MeetingFacts facts, string status = "completed",
        bool workerAssigned = true, Guid? tenant = null) =>
        PpData.Session(events, tenant: tenant, duration: 720) with
        {
            Channel = SessionContext.MeetingChannel, Visitor = null, Status = status, WorkerAssigned = workerAssigned, Meeting = facts,
        };

    private static BriefService Service(ILlmClient llm) => new(
        new TranscriptSource(new FileObjectStore(Path.GetTempPath()), NullLogger<TranscriptSource>.Instance),
        new BriefGenerator(llm, Schema, NullLogger<BriefGenerator>.Instance), Schema,
        MsOptions.Create(new PostProcessingOptions { AdminConsoleUrl = "https://console.test" }), TimeProvider.System,
        NullLogger<BriefService>.Instance);

    private static JsonObject MeetingModelBrief()
    {
        var brief = PpData.ModelBrief("warm");
        brief["buyer"] = new JsonObject { ["name"] = "Priya Shah", ["email_masked"] = null, ["company"] = "Acme Logistics", ["role"] = null };
        return brief;
    }

    [Fact]
    public async Task A_meeting_brief_uses_prompt_v2_and_carries_participants_and_the_outcome()
    {
        var llm = new FakeLlm(MeetingModelBrief().ToJsonString());
        var session = MeetingSession(MeetingTalk(), Facts());
        var result = await Service(llm).BuildAsync(PpData.Completed(session), session, default);

        Assert.Empty(await Schema.ValidateBriefAsync(result.Stored.BodyJson));
        Assert.Equal("brief@v2", result.Stored.PromptVersion);
        var prompt = Assert.Single(Assert.Single(llm.Calls)).Content;
        Assert.Contains("given in a video meeting", prompt, StringComparison.Ordinal);
        Assert.Contains("\"outcome\":\"completed\"", prompt, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"Priya Shah\",\"is_host\":false,\"talk_time_s\":6,\"turns\":2", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("rahul@seller.test", prompt, StringComparison.Ordinal);

        var body = JsonNode.Parse(result.Stored.BodyJson)!;
        Assert.Equal("completed", body["meeting"]!["outcome"]!.GetValue<string>());
        Assert.Equal(720, body["meeting"]!["in_call_s"]!.GetValue<int>());
        var people = body["buyer"]!["participants"]!.AsArray();
        Assert.Equal(["Rahul Rep", "Priya Shah"], people.Select(p => p!["name"]!.GetValue<string>()));
        Assert.Equal("p***@acme.com", people[1]!["email_masked"]!.GetValue<string>());
        Assert.Equal(["What is the pricing for 25 seats?", "can it export to Excel"],
            people[1]!["questions"]!.AsArray().Select(q => q!.GetValue<string>()));
        Assert.True(people[0]!["is_host"]!.GetValue<bool>());
        Assert.DoesNotContain("priya.shah@acme.com", result.Stored.BodyJson, StringComparison.Ordinal);
        Assert.DoesNotContain("rahul@seller.test", result.Stored.BodyJson, StringComparison.Ordinal);
        Assert.Equal(2, result.Brief.Buyer.Participants!.Count);
        Assert.NotNull(result.Brief.Meeting);
    }

    [Fact]
    public async Task Widget_briefs_keep_prompt_v1_and_get_no_meeting_fields()
    {
        var llm = new FakeLlm(PpData.ModelBrief().ToJsonString());
        var session = PpData.Session(PpData.Conversation());
        var result = await Service(llm).BuildAsync(PpData.Completed(session), session, default);
        Assert.Equal(BriefPrompt.PromptVersion, result.Stored.PromptVersion);
        var body = JsonNode.Parse(result.Stored.BodyJson)!.AsObject();
        Assert.False(body.ContainsKey("meeting"));
        Assert.False(body["buyer"]!.AsObject().ContainsKey("participants"));
        Assert.DoesNotContain("video meeting", Assert.Single(Assert.Single(llm.Calls)).Content, StringComparison.Ordinal);
    }

    [Fact]
    public void Model_schema_leaves_participants_and_meeting_to_code()
    {
        Assert.False(Schema.ModelJson["properties"]!.AsObject().ContainsKey("meeting"));
        Assert.False(Schema.ModelJson["properties"]!["buyer"]!["properties"]!.AsObject().ContainsKey("participants"));
        Assert.True(Schema.FullJson["properties"]!["buyer"]!["properties"]!.AsObject().ContainsKey("participants"));
    }

    [Fact]
    public void Prompt_v2_is_documented_and_needs_the_meeting_variables()
    {
        var doc = File.ReadAllText(RepoFile("docs", "build", "05-prompts.md")).Replace("\r\n", "\n", StringComparison.Ordinal);
        var template = File.ReadAllText(RepoFile("apps", "control-plane", "src", "DemoAgent.PostProcessing", "Prompts", "brief", "v2.md"))
            .Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
        Assert.Contains(template, doc, StringComparison.Ordinal);
        var v1Only = new Dictionary<string, string>
        {
            ["fields_json"] = "[]", ["visitor_json"] = "{}", ["events_compact"] = "(none)", ["transcript_text"] = "t", ["brief_schema_json"] = "S",
        };
        Assert.Throws<InvalidOperationException>(() => BriefPrompt.Render(BriefPrompt.V2, v1Only));
        Assert.Throws<ArgumentOutOfRangeException>(() => BriefPrompt.Render("v9", v1Only));
        Assert.Equal("brief@v2", BriefPrompt.VersionTag(BriefPrompt.V2));
    }

    [Fact]
    public async Task A_waiting_room_timeout_without_speech_gets_a_facts_only_brief_without_a_model_call()
    {
        var llm = new FakeLlm();
        var session = MeetingSession([], Facts("left", "waiting_room_timeout", admitted: false), status: "failed", workerAssigned: false);
        var completed = PpData.Completed(session, new Dictionary<string, string>(), []);
        var result = await Service(llm).BuildAsync(completed, session, default);

        Assert.Empty(llm.Calls);
        Assert.Empty(await Schema.ValidateBriefAsync(result.Stored.BodyJson));
        Assert.Equal(LeadScore.Cold, result.Brief.LeadScore);
        Assert.StartsWith("The agent waited in the Zoom meeting's waiting room", result.Brief.Summary, StringComparison.Ordinal);
        Assert.Contains("No participant spoke", result.Brief.Summary, StringComparison.Ordinal);
        var body = JsonNode.Parse(result.Stored.BodyJson)!;
        Assert.Equal("waiting_room_timeout", body["meeting"]!["outcome"]!.GetValue<string>());
        Assert.False(body["meeting"]!["admitted"]!.GetValue<bool>());
        Assert.Null(body["meeting"]!["in_call_s"]);
        Assert.Equal(2, body["buyer"]!["participants"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("removed_by_host", true, "The host removed the agent from the Zoom meeting after 12 min.")]
    [InlineData("removed_by_host", false, "The host removed the agent from the Zoom meeting before it was admitted")]
    [InlineData("not_admitted", false, "The agent was not admitted")]
    [InlineData("bot_failed", false, "The agent could not join")]
    [InlineData("completed", true, "The agent demoed Fixture CRM in a Zoom meeting for 12 min.")]
    public void Fallback_summaries_say_what_happened(string outcome, bool admitted, string expected)
    {
        var session = MeetingSession(MeetingTalk(), Facts());
        var stats = ParticipantStats.Build(Facts().Participants, TranscriptSource.FromEvents(session.Events), "Ava", "Ava");
        var meeting = new MeetingSummary("zoom", outcome, admitted, admitted ? 720 : null, stats);
        var turns = TranscriptCleaner.Clean(TranscriptSource.FromEvents(session.Events), [], new SpeakerLabels("Ava", null));
        var request = new BriefRequest(session, turns, new Dictionary<string, string?>(), [], meeting);

        var body = BriefFallback.Build(request, "model unavailable");

        Assert.StartsWith(expected, body["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("2 participant(s) spoke 3 times", body["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(["What is the pricing for 25 seats?", "can it export to Excel"],
            body["questions"]!.AsArray().Select(q => q!["text"]!.GetValue<string>()));
    }

    // ---- MeetingEndedHandler ----

    private sealed record Rig(MeetingEndedHandler Handler, FakeSessionDataStore Store, FakePublisher Publisher, FakeEmailSender Email);

    private static Rig Handler()
    {
        var store = new FakeSessionDataStore { Targets = new DeliveryTargets(["sales@acme.test"], [], []) };
        var publisher = new FakePublisher();
        var email = new FakeEmailSender();
        var options = MsOptions.Create(new PostProcessingOptions { SettleSeconds = 0, AdminConsoleUrl = "https://console.test" });
        var metrics = DeliveryTests.Metrics();
        var pipeline = new SessionCompletedHandler(store, Service(new FakeLlm()),
            new BriefDelivery(email, new FakeSlackNotifier(), new MemorySecretStore(), metrics, NullLogger<BriefDelivery>.Instance),
            UsageMeterTests.Meter(new FakeUsageStore(), email), publisher, metrics, options, TimeProvider.System, NullLogger<SessionCompletedHandler>.Instance);
        return new Rig(new MeetingEndedHandler(store, pipeline, options, TimeProvider.System, NullLogger<MeetingEndedHandler>.Instance),
            store, publisher, email);
    }

    private static MeetingBotStateChanged Ended(SessionContext session, MeetingBotState to = MeetingBotState.Left, string? detail = null,
        Guid? tenant = null) =>
        new(PpData.Start.AddMinutes(10), session.SessionId, detail, MeetingBotState.Waiting_room, Guid.CreateVersion7(), Guid.CreateVersion7(),
            1, PpData.Start.AddMinutes(10), session.SessionId, tenant ?? session.TenantId, to);

    [Fact]
    public async Task A_bot_that_timed_out_in_the_lobby_still_produces_a_delivered_brief()
    {
        var rig = Handler();
        var session = MeetingSession([], Facts("left", "waiting_room_timeout", admitted: false), status: "failed", workerAssigned: false);
        rig.Store.Sessions[(session.TenantId, session.SessionId)] = session;

        await rig.Handler.HandleAsync(Ended(session, detail: "waiting_room_timeout"), default);
        await rig.Handler.HandleAsync(Ended(session, detail: "waiting_room_timeout"), default);

        var stored = Assert.Single(rig.Store.Briefs.Values);
        Assert.Equal(("fallback", "brief@v2", LeadScore.Cold), (stored.Model, stored.PromptVersion, stored.LeadScore));
        Assert.Contains("waiting_room_timeout", stored.BodyJson, StringComparison.Ordinal);
        Assert.Single(rig.Email.Sent);
        Assert.Contains("Waiting room timeout", rig.Email.Sent[0].Html, StringComparison.Ordinal);
        Assert.Equal(2, rig.Publisher.Sent.Count);
        Assert.All(rig.Publisher.Sent, s => Assert.Equal(stored.BriefId, Assert.IsType<BriefReady>(s.Message).BriefId));
    }

    [Fact]
    public async Task A_bot_removed_from_the_lobby_by_the_host_produces_a_brief()
    {
        var rig = Handler();
        var session = MeetingSession([], Facts("left", "bot_kicked_from_waiting_room", admitted: false), status: "failed",
            workerAssigned: false);
        rig.Store.Sessions[(session.TenantId, session.SessionId)] = session;

        await rig.Handler.HandleAsync(Ended(session, detail: "bot_kicked_from_waiting_room"), default);

        var body = JsonNode.Parse(Assert.Single(rig.Store.Briefs.Values).BodyJson)!;
        Assert.Equal("removed_by_host", body["meeting"]!["outcome"]!.GetValue<string>());
        Assert.StartsWith("The host removed the agent", body["summary"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sessions_a_worker_ran_cancelled_bots_and_other_states_are_left_alone()
    {
        var rig = Handler();
        var ran = MeetingSession(MeetingTalk(), Facts("left", "bot_kicked_from_call"), status: "completed", workerAssigned: true);
        var cancelled = MeetingSession([], Facts("left", "cancelled", admitted: false), status: "failed", workerAssigned: false);
        var widget = PpData.Session([]) with { Status = "failed", WorkerAssigned = false };
        foreach (var s in new[] { ran, cancelled, widget })
        {
            rig.Store.Sessions[(s.TenantId, s.SessionId)] = s;
        }

        await rig.Handler.HandleAsync(Ended(ran), default);
        await rig.Handler.HandleAsync(Ended(cancelled, detail: "cancelled"), default);
        await rig.Handler.HandleAsync(Ended(cancelled), default);
        await rig.Handler.HandleAsync(Ended(widget), default);
        await rig.Handler.HandleAsync(Ended(cancelled, to: MeetingBotState.In_call), default);
        await rig.Handler.HandleAsync(Ended(cancelled, tenant: Guid.Empty), default);
        await rig.Handler.HandleAsync(Ended(cancelled, tenant: Guid.CreateVersion7()), default);

        Assert.Empty(rig.Store.Briefs);
        Assert.Empty(rig.Publisher.Sent);
    }

    [Fact]
    public async Task A_failed_bot_without_a_worker_gets_a_bot_failed_brief()
    {
        var rig = Handler();
        var session = MeetingSession([], Facts("failed", "provider_error", admitted: false), status: "failed", workerAssigned: false);
        rig.Store.Sessions[(session.TenantId, session.SessionId)] = session;
        await rig.Handler.HandleAsync(Ended(session, to: MeetingBotState.Failed, detail: "provider_error"), default);
        Assert.Contains("\"outcome\":\"bot_failed\"", Assert.Single(rig.Store.Briefs.Values).BodyJson, StringComparison.Ordinal);
    }

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
        {
            dir = dir.Parent;
        }

        return Path.Combine([dir?.FullName ?? throw new InvalidOperationException("repo root not found"), .. parts]);
    }
}
