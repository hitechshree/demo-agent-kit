extern alias postprocessing;
using DemoAgent.Shared.Email;

using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Secrets;
using postprocessing::DemoAgent.PostProcessing.Delivery;
using postprocessing::DemoAgent.PostProcessing.Llm;
using postprocessing::DemoAgent.PostProcessing.Sessions;

namespace DemoAgent.UnitTests.PostProcessing;

/// <summary>Scripted model: each call takes the next answer (a string, or an exception to throw).</summary>
internal sealed class FakeLlm(params object[] answers) : ILlmClient
{
    private readonly Queue<object> _answers = new(answers);

    public List<IReadOnlyList<LlmMessage>> Calls { get; } = [];

    public string Model => "fake/brief-model";

    public Task<string> CompleteJsonAsync(IReadOnlyList<LlmMessage> messages, CancellationToken ct)
    {
        Calls.Add([.. messages]);
        var next = _answers.Count > 0 ? _answers.Dequeue() : throw new LlmException("no scripted answer");
        return next is Exception ex ? Task.FromException<string>(ex) : Task.FromResult((string)next);
    }
}

internal sealed class FakeEmailSender(bool enabled = true) : IEmailSender
{
    public List<EmailMessage> Sent { get; } = [];

    public bool Fail { get; set; }

    public bool Enabled => enabled;

    public Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        if (Fail)
        {
            throw new System.Net.Mail.SmtpException("smtp down");
        }

        Sent.Add(message);
        return Task.CompletedTask;
    }
}

internal sealed class FakeSlackNotifier : ISlackNotifier
{
    public List<(string Url, string Payload)> Posted { get; } = [];

    public Task PostAsync(string webhookUrl, string payloadJson, CancellationToken ct)
    {
        SlackWebhookNotifier.Validate(webhookUrl, ["hooks.slack.com"]);
        Posted.Add((webhookUrl, payloadJson));
        return Task.CompletedTask;
    }
}

internal sealed class MemorySecretStore : ISecretStore
{
    public Dictionary<string, IReadOnlyDictionary<string, string>> Values { get; } = new(StringComparer.Ordinal);

    public Task<IReadOnlyDictionary<string, string>?> GetAsync(string secretRef, CancellationToken ct) =>
        Task.FromResult(Values.GetValueOrDefault(secretRef));

    public Task SetAsync(string secretRef, IReadOnlyDictionary<string, string> value, CancellationToken ct)
    {
        Values[secretRef] = value;
        return Task.CompletedTask;
    }
}

internal sealed class FakeSessionDataStore : ISessionDataStore
{
    public Dictionary<(Guid Tenant, Guid Session), SessionContext> Sessions { get; } = [];

    public Dictionary<Guid, StoredBrief> Briefs { get; } = [];

    public DeliveryTargets Targets { get; set; } = DeliveryTargets.None;

    public Task<SessionContext?> LoadAsync(Guid tenantId, Guid sessionId, CancellationToken ct) =>
        Task.FromResult(Sessions.GetValueOrDefault((tenantId, sessionId)));

    public Task<StoredBrief?> FindBriefAsync(Guid tenantId, Guid sessionId, CancellationToken ct) =>
        Task.FromResult(Briefs.GetValueOrDefault(sessionId));

    public Task<bool> InsertBriefAsync(Guid tenantId, StoredBrief brief, CancellationToken ct) =>
        Task.FromResult(Briefs.TryAdd(brief.SessionId, brief));

    public Task<DeliveryTargets> DeliveryTargetsAsync(Guid tenantId, CancellationToken ct) => Task.FromResult(Targets);
}

/// <summary>Builders for sessions, events and model answers.</summary>
internal static class PpData
{
    public static readonly DateTimeOffset Start = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    public static readonly IReadOnlyList<QualificationField> Fields =
    [
        new("role", true), new("team_size", true), new("current_tool", false), new("timeline", false), new("budget_authority", false),
    ];

    public static StoredEvent Event(int second, string type, string actor, object payload, string? turn = null) =>
        new(Start.AddSeconds(second), turn, type, actor, JsonSerializer.SerializeToElement(payload));

    public static StoredEvent Say(int second, string actor, string text, string? turn = null, string? speaker = null) =>
        Event(second, "utterance.final", actor, new { text, language = "en", speaker_name = speaker }, turn);

    public static SessionContext Session(IReadOnlyList<StoredEvent> events, Guid? tenant = null, Guid? session = null, int? duration = 900,
        VisitorInfo? visitor = null, string? transcriptRef = null) =>
        new(session ?? Guid.CreateVersion7(), tenant ?? Guid.CreateVersion7(), "Fixture Co", "Fixture CRM", "Ava", Fields,
            visitor ?? new VisitorInfo(Guid.CreateVersion7(), "Priya S", "priya.s@acme.com", "Acme Logistics", null),
            "widget", "en", duration, transcriptRef, null, events);

    public static IReadOnlyList<StoredEvent> Conversation() =>
    [
        Say(1, "agent", "Hi, I'm Ava. What would you like to see?", "t_0001"),
        Say(5, "visitor", "Show me the sales reports.", "t_0002"),
        Event(7, "tool.call", "agent", new { tool = "navigate", args = new { page_key = "reports.sales" } }, "t_0002"),
        Say(9, "agent", "Here is the sales report by region.", "t_0002"),
        Say(20, "visitor", "We have 25 reps and need this this quarter.", "t_0003"),
        Event(21, "qualification.recorded", "agent", new { field = "team_size", value = "25", confidence = 0.9 }, "t_0003"),
        Event(22, "qualification.recorded", "agent", new { field = "timeline", value = "this quarter", confidence = 0.8 }, "t_0003"),
        Say(40, "visitor", "What is the pricing for 25 seats?", "t_0004"),
        Event(41, "open_question", "agent", new { text = "Pricing for 25 seats" }, "t_0004"),
        Say(60, "visitor", "Can I export to Excel?", "t_0005"),
        Event(70, "booking.made", "agent", new { slot = "2026-12-18T10:00:00Z" }, "t_0006"),
    ];

    public static SessionCompleted Completed(SessionContext session, IReadOnlyDictionary<string, string>? qualification = null,
        IReadOnlyList<string>? openQuestions = null) =>
        new(null, session.SessionId, 0.12, EndReason.Buyer_done, Start.AddMinutes(15), Guid.CreateVersion7(),
            openQuestions ?? ["SAML with Ping Identity"],
            qualification ?? new Dictionary<string, string> { ["role"] = "Head of Sales Ops" }, null, 1, Start.AddMinutes(15),
            session.SessionId, session.TenantId, session.TranscriptRef, new Usage(900, 1000, 300, 0, 2, 400, 300, 2000));

    /// <summary>A valid model answer (brief.json without ids and links).</summary>
    public static JsonObject ModelBrief(string score = "hot") => new()
    {
        ["buyer"] = new JsonObject { ["name"] = "Priya S", ["email_masked"] = null, ["company"] = "Acme Logistics", ["role"] = null },
        ["summary"] = "Priya from Acme Logistics reviewed sales reports and asked about pricing. Reach her at +91 98765 43210.",
        ["use_case"] = "Sales reporting for 25 reps.",
        ["features_viewed"] = new JsonArray(new JsonObject { ["feature"] = "Sales reports", ["seconds"] = 140 }),
        ["questions"] = new JsonArray(new JsonObject { ["text"] = "What is the pricing for 25 seats?", ["answered"] = false }),
        ["objections"] = new JsonArray(),
        ["qualification"] = new JsonObject { ["role"] = null, ["team_size"] = "25", ["timeline"] = null },
        ["lead_score"] = score,
        ["lead_score_reasons"] = new JsonArray("Confirmed timeline this quarter", "Asked about pricing"),
        ["follow_up_question"] = "Which CRM fields must sync?",
        ["next_step"] = "Technical call booked",
        ["open_questions"] = new JsonArray("SAML with Ping Identity"),
        ["language"] = "en",
    };
}
