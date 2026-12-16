using System.Text.Json.Nodes;
using DemoAgent.PostProcessing.Meetings;
using DemoAgent.PostProcessing.Scoring;
using DemoAgent.PostProcessing.Sessions;
using DemoAgent.PostProcessing.Transcripts;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Options;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// Builds the brief of one finished session: cleaned transcript, model draft (or fallback), lead score, and a final
/// check against the full brief.json contract.
/// </summary>
public sealed partial class BriefService(TranscriptSource transcripts, BriefGenerator generator, BriefSchema schema,
    IOptions<PostProcessingOptions> options, TimeProvider clock, ILogger<BriefService> logger)
{
    public async Task<BriefResult> BuildAsync(SessionCompleted completed, SessionContext session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(completed);
        ArgumentNullException.ThrowIfNull(session);
        var (utterances, interruptions) = await transcripts.LoadAsync(session, ct).ConfigureAwait(false);
        var turns = TranscriptCleaner.Clean(utterances, interruptions, new SpeakerLabels(session.PersonaName, session.Visitor?.Name));
        var request = new BriefRequest(session, turns, KnownQualification(completed, session.Events), OpenQuestions(completed, session.Events),
            session.IsMeeting ? Meeting(session, utterances, completed.EndReason) : null, options.Value.BriefMaskTranscript);
        var draft = await generator.GenerateAsync(request, ct).ConfigureAwait(false);
        var briefId = Guid.CreateVersion7();

        var result = await FinishAsync(draft, request, completed, briefId, ct).ConfigureAwait(false);
        if (result is null && draft.FromModel)
        {
            LogFinalInvalid(session.SessionId);
            draft = new BriefDraft(BriefFallback.Build(request, "brief failed the contract"), BriefFallback.ModelName, draft.Attempts);
            result = await FinishAsync(draft, request, completed, briefId, ct).ConfigureAwait(false);
        }

        return result ?? throw new InvalidOperationException("The fallback brief does not match brief.json.");
    }

    private async Task<BriefResult?> FinishAsync(BriefDraft draft, BriefRequest request, SessionCompleted completed, Guid briefId, CancellationToken ct)
    {
        var formula = LeadScorer.Score(Signals(draft, request, completed));
        var (body, score) = BriefAssembler.Assemble(draft, request, formula, briefId, clock.GetUtcNow(), options.Value.AdminConsoleUrl);
        var json = body.ToJsonString();
        if ((await schema.ValidateBriefAsync(json).ConfigureAwait(false)).Count > 0)
        {
            return null;
        }

        var brief = MessageJson.Deserialize<Brief>(System.Text.Encoding.UTF8.GetBytes(json))
            ?? throw new InvalidOperationException("The brief did not deserialize.");
        return new BriefResult(new StoredBrief(briefId, request.Session.SessionId, json, score, draft.Model,
            BriefPrompt.VersionTag(request.PromptVersion)), brief, draft);
    }

    /// <summary>Outcome, time in the call and participants of a meeting session (ADR 0035).</summary>
    internal static MeetingSummary Meeting(SessionContext session, IReadOnlyList<RawUtterance> utterances, EndReason endReason)
    {
        var facts = session.Meeting ?? MeetingFacts.None;
        var participants = ParticipantStats.Build(facts.Participants, utterances, session.PersonaName, facts.BotName);
        int? inCall = facts.AdmittedAt is { } admitted && facts.LeftAt is { } left && left >= admitted
            ? (int)Math.Min((left - admitted).TotalSeconds, int.MaxValue)
            : facts.AdmittedAt is not null ? session.DurationSeconds : null;
        return new MeetingSummary(facts.Platform, MeetingOutcomes.Classify(facts, endReason), facts.AdmittedAt is not null, inCall,
            participants);
    }

    internal static LeadSignals Signals(BriefDraft draft, BriefRequest request, SessionCompleted completed)
    {
        var qualification = new Dictionary<string, string?>(request.Qualification, StringComparer.Ordinal);
        var modelOnly = new HashSet<string>(StringComparer.Ordinal);
        if (draft.FromModel && draft.Body["qualification"] is JsonObject fromModel)
        {
            foreach (var (key, value) in fromModel)
            {
                if (!qualification.TryGetValue(key, out var known) || string.IsNullOrWhiteSpace(known))
                {
                    qualification[key] = value?.GetValue<string>();
                    modelOnly.Add(key);
                }
            }
        }

        // Pricing is detected in what the buyer said, not in the model's paraphrase (ADR 0046).
        var pricing = request.Turns.Where(t => t.IsBuyer).Select(t => t.Text).Any(LeadScorer.MentionsPricing);
        var duration = request.Session.DurationSeconds ?? (int)Math.Clamp(completed.Usage.DurationS, 0, 86_400);
        var booked = request.Session.Events.Any(e => e.Type == "booking.made");
        return new LeadSignals(request.Session.QualificationFields, qualification, request.BuyerTurns, duration, booked, pricing, modelOnly);
    }

    /// <summary>Answers from <c>qualification.recorded</c> events, overridden by the worker's final SessionCompleted values.</summary>
    internal static IReadOnlyDictionary<string, string?> KnownQualification(SessionCompleted completed, IReadOnlyList<StoredEvent> events)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var e in events.Where(e => e.Type == "qualification.recorded"))
        {
            if (e.Text("field") is { Length: > 0 and <= 64 } field && e.Text("value") is { Length: > 0 } value)
            {
                result[field] = value.Length > 300 ? value[..300] : value;
            }
        }

        foreach (var (key, value) in completed.Qualification ?? new Dictionary<string, string>())
        {
            if (key.Length is > 0 and <= 64 && !string.IsNullOrWhiteSpace(value))
            {
                result[key] = value.Length > 300 ? value[..300] : value;
            }
        }

        return result;
    }

    internal static IReadOnlyList<string> OpenQuestions(SessionCompleted completed, IReadOnlyList<StoredEvent> events) =>
        [.. (completed.OpenQuestions ?? []).Concat(events.Where(e => e.Type == "open_question").Select(e => e.Text("text") ?? ""))
            .Where(q => !string.IsNullOrWhiteSpace(q)).Select(q => q.Length > 300 ? q[..300] : q)
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    [LoggerMessage(Level = LogLevel.Warning, Message = "Brief for session {SessionId} failed the full contract; using the fallback")]
    private partial void LogFinalInvalid(Guid sessionId);
}
