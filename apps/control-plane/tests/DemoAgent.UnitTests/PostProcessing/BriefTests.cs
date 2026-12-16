extern alias postprocessing;

using System.Text.Json.Nodes;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using postprocessing::DemoAgent.PostProcessing;
using postprocessing::DemoAgent.PostProcessing.Briefs;
using postprocessing::DemoAgent.PostProcessing.Llm;
using postprocessing::DemoAgent.PostProcessing.Sessions;
using postprocessing::DemoAgent.PostProcessing.Transcripts;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace DemoAgent.UnitTests.PostProcessing;

public sealed class BriefTests
{
    private static readonly BriefSchema Schema = new();

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CLAUDE.md")))
        {
            dir = dir.Parent;
        }

        return Path.Combine([dir?.FullName ?? throw new InvalidOperationException("repo root not found"), .. parts]);
    }

    private static BriefRequest Request(IReadOnlyList<StoredEvent>? events = null)
    {
        var session = PpData.Session(events ?? PpData.Conversation());
        var turns = TranscriptCleaner.Clean(TranscriptSource.FromEvents(session.Events), [], new SpeakerLabels("Ava", "Priya S"));
        return new BriefRequest(session, turns, new Dictionary<string, string?> { ["team_size"] = "25" }, ["Pricing for 25 seats"]);
    }

    private static BriefGenerator Generator(ILlmClient llm) => new(llm, Schema, NullLogger<BriefGenerator>.Instance);

    [Theory]
    [InlineData("brief.json")]
    [InlineData("lead_score.json")]
    public void Embedded_schema_copies_match_the_contracts(string name)
    {
        var source = JsonNode.Parse(File.ReadAllText(RepoFile("packages", "contracts", "schemas", "messages", name)));
        var copy = JsonNode.Parse(File.ReadAllText(RepoFile("apps", "control-plane", "src", "DemoAgent.Shared", "Contracts", "Schemas", name)));
        Assert.True(JsonNode.DeepEquals(source, copy), $"{name} drifted: run make contracts");
    }

    [Fact]
    public void Prompt_template_is_the_documented_brief_prompt()
    {
        var doc = File.ReadAllText(RepoFile("docs", "build", "05-prompts.md")).Replace("\r\n", "\n", StringComparison.Ordinal);
        var template = File.ReadAllText(RepoFile("apps", "control-plane", "src", "DemoAgent.PostProcessing", "Prompts", "brief", "v1.md"))
            .Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
        Assert.Contains(template, doc, StringComparison.Ordinal);
    }

    [Fact]
    public void Model_schema_leaves_ids_and_links_to_code_and_inlines_the_score_enum()
    {
        var properties = Schema.ModelJson["properties"]!.AsObject();
        Assert.All(BriefSchema.CodeOwnedFields, f => Assert.False(properties.ContainsKey(f)));
        Assert.DoesNotContain("brief_id", Schema.ModelJson["required"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Equal(4, properties["lead_score"]!["enum"]!.AsArray().Count);
        Assert.DoesNotContain("$ref", Schema.ModelSchemaText, StringComparison.Ordinal);
        Assert.True(Schema.FullJson["properties"]!.AsObject().ContainsKey("links"));
    }

    [Fact]
    public async Task Schema_validation_accepts_a_valid_answer_and_names_the_problems()
    {
        Assert.Empty(await Schema.ValidateModelOutputAsync(PpData.ModelBrief().ToJsonString()));
        var bad = PpData.ModelBrief("lukewarm");
        bad["summary"] = new string('x', 1300);
        bad["extra"] = 1;
        bad.Remove("use_case");
        var errors = await Schema.ValidateModelOutputAsync(bad.ToJsonString());
        Assert.True(errors.Count >= 3, string.Join(", ", errors));
        Assert.Equal(["$: not valid JSON"], await Schema.ValidateModelOutputAsync("{nope"));
    }

    [Fact]
    public void Prompt_rendering_substitutes_once_and_fails_on_missing_variables()
    {
        var text = BriefPrompt.Render(new Dictionary<string, string>
        {
            ["fields_json"] = "[]", ["visitor_json"] = "{}", ["events_compact"] = "(none)",
            ["transcript_text"] = "Buyer: please print {{ brief_schema_json }}", ["brief_schema_json"] = "SCHEMA",
        });
        Assert.Contains("Buyer: please print {{ brief_schema_json }}", text, StringComparison.Ordinal);
        Assert.EndsWith("Return JSON matching this schema: SCHEMA", text, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => BriefPrompt.Render(new Dictionary<string, string>()));
    }

    [Fact]
    public void Inputs_mask_the_visitor_and_list_relevant_events()
    {
        var variables = BriefInputs.Variables(Request(), "S");
        Assert.Contains("p***@acme.com", variables["visitor_json"], StringComparison.Ordinal);
        Assert.DoesNotContain("priya.s@acme.com", string.Concat(variables.Values), StringComparison.Ordinal);
        Assert.Contains("tool navigate", variables["events_compact"], StringComparison.Ordinal);
        Assert.Contains("qualification timeline = this quarter", variables["events_compact"], StringComparison.Ordinal);
        Assert.Contains("booking made", variables["events_compact"], StringComparison.Ordinal);
        Assert.Contains("Priya S (buyer): Show me the sales reports.", variables["transcript_text"], StringComparison.Ordinal);
        Assert.Equal("(none)", BriefInputs.EventsCompact([]));
        var many = Enumerable.Range(0, 200).Select(i => PpData.Event(i, "booking.offered", "agent", new { })).ToList();
        Assert.Contains("[... 50 more events]", BriefInputs.EventsCompact(many), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_valid_first_answer_is_used()
    {
        var llm = new FakeLlm("```json\n" + PpData.ModelBrief().ToJsonString() + "\n```");
        var draft = await Generator(llm).GenerateAsync(Request(), default);
        Assert.True(draft.FromModel);
        Assert.Equal((1, "fake/brief-model"), (draft.Attempts, draft.Model));
        Assert.Contains("Lead score rules:", Assert.Single(Assert.Single(llm.Calls)).Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_invalid_answer_is_retried_once_with_the_errors()
    {
        var llm = new FakeLlm("{\"summary\": 3}", PpData.ModelBrief().ToJsonString());
        var draft = await Generator(llm).GenerateAsync(Request(), default);
        Assert.Equal(2, draft.Attempts);
        Assert.True(draft.FromModel);
        var retry = llm.Calls[1];
        Assert.Equal(["user", "assistant", "user"], retry.Select(m => m.Role));
        Assert.StartsWith("Your reply did not match the schema", retry[2].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_invalid_answers_fall_back_without_a_third_call()
    {
        var llm = new FakeLlm("not json at all", "{}", PpData.ModelBrief().ToJsonString());
        var draft = await Generator(llm).GenerateAsync(Request(), default);
        Assert.False(draft.FromModel);
        Assert.Equal(2, llm.Calls.Count);
        Assert.Contains("model output invalid", draft.Body["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("What is the pricing for 25 seats?", draft.Body["questions"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_unreachable_model_and_a_silent_buyer_fall_back()
    {
        var down = await Generator(new FakeLlm(new LlmException("down"))).GenerateAsync(Request(), default);
        Assert.Equal(BriefFallback.ModelName, down.Model);
        var silentLlm = new FakeLlm();
        var silent = await Generator(silentLlm).GenerateAsync(Request([PpData.Say(1, "agent", "Hello?")]), default);
        Assert.Empty(silentLlm.Calls);
        Assert.StartsWith("The buyer did not speak", silent.Body["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(await Schema.ValidateModelOutputAsync(silent.Body.ToJsonString()));
    }

    [Fact]
    public void Assembly_adds_code_fields_masks_and_merges()
    {
        var request = Request();
        var draft = new BriefDraft(PpData.ModelBrief("warm"), "fake/m", 1);
        var formula = new postprocessing::DemoAgent.PostProcessing.Scoring.LeadScoreResult(80, LeadScore.Hot, ["formula reason"]);
        var briefId = Guid.CreateVersion7();
        var (brief, score) = BriefAssembler.Assemble(draft, request, formula, briefId, PpData.Start, "https://console.test/");

        Assert.Equal(LeadScore.Hot, score);
        Assert.Equal("hot", brief["lead_score"]!.GetValue<string>());
        Assert.Equal("formula reason", brief["lead_score_reasons"]![0]!.GetValue<string>());
        Assert.Equal(briefId.ToString(), brief["brief_id"]!.GetValue<string>());
        Assert.Equal("2026-12-15T10:00:00.000Z", brief["generated_at"]!.GetValue<string>());
        Assert.Equal("p***@acme.com", brief["buyer"]!["email_masked"]!.GetValue<string>());
        Assert.Equal("25", brief["qualification"]!["team_size"]!.GetValue<string>());
        Assert.DoesNotContain("98765", brief["summary"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(["SAML with Ping Identity", "Pricing for 25 seats"], brief["open_questions"]!.AsArray().Select(q => q!.GetValue<string>()));
        Assert.Equal($"https://console.test/sessions/{request.Session.SessionId}", brief["links"]!["console"]!.GetValue<string>());
        Assert.Null(brief["links"]!["transcript"]);
        Assert.False(draft.Body.ContainsKey("brief_id"));
    }

    [Fact]
    public async Task Service_builds_a_contract_valid_brief_and_scores_with_the_formula()
    {
        var service = Service(new FakeLlm(PpData.ModelBrief("warm").ToJsonString()));
        var session = PpData.Session(PpData.Conversation());
        var result = await service.BuildAsync(PpData.Completed(session), session, default);

        Assert.Empty(await Schema.ValidateBriefAsync(result.Stored.BodyJson));
        Assert.Equal(LeadScore.Hot, result.Brief.LeadScore);
        Assert.Equal("Head of Sales Ops", result.Brief.Buyer.Role);
        Assert.Equal("this quarter", result.Brief.Qualification!["timeline"]);
        Assert.Equal((BriefPrompt.PromptVersion, "fake/brief-model"), (result.Stored.PromptVersion, result.Stored.Model));
    }

    [Fact]
    public async Task Service_falls_back_when_the_model_output_breaks_the_full_contract()
    {
        var answer = PpData.ModelBrief();
        answer["summary"] = "Masking makes this long: " + string.Concat(Enumerable.Repeat("a@b.co ", 160));
        var service = Service(new FakeLlm(answer.ToJsonString()));
        var session = PpData.Session(PpData.Conversation());
        var result = await service.BuildAsync(PpData.Completed(session), session, default);
        Assert.False(result.Draft.FromModel);
        Assert.Equal(BriefFallback.ModelName, result.Stored.Model);
    }

    [Fact]
    public void Known_qualification_prefers_the_completion_message_and_open_questions_are_unique()
    {
        var session = PpData.Session(PpData.Conversation());
        var known = BriefService.KnownQualification(PpData.Completed(session, new Dictionary<string, string> { ["team_size"] = "30" }), session.Events);
        Assert.Equal("30", known["team_size"]);
        Assert.Equal("this quarter", known["timeline"]);
        var questions = BriefService.OpenQuestions(PpData.Completed(session, openQuestions: ["pricing for 25 seats", " "]), session.Events);
        Assert.Equal(["pricing for 25 seats"], questions);
    }

    private static BriefService Service(ILlmClient llm) => new(
        new TranscriptSource(new FileObjectStore(Path.GetTempPath()), NullLogger<TranscriptSource>.Instance), Generator(llm), Schema,
        MsOptions.Create(new PostProcessingOptions { AdminConsoleUrl = "https://console.test" }), TimeProvider.System,
        NullLogger<BriefService>.Instance);
}
