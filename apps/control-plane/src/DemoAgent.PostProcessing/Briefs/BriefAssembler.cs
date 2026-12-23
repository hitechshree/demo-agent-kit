using System.Globalization;
using System.Text.Json.Nodes;
using DemoAgent.PostProcessing.Meetings;
using DemoAgent.PostProcessing.Scoring;
using DemoAgent.PostProcessing.Transcripts;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Security;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// Completes a draft into a contract brief: ids, timestamp and links from code; buyer facts from the visitor record
/// (email always masked); qualification answers and open questions the worker recorded but the model left out; the
/// final lead score (<see cref="LeadScorer.Combine"/>: the formula band; the model can only lower it to disqualified);
/// and every free-text value masked for emails and phone numbers, with links removed and domains defanged (ADR 0046)
/// (hard rule 12).
/// </summary>
public static class BriefAssembler
{
    private const int MaxOpenQuestions = 20;

    public static (JsonObject Brief, LeadScore Score) Assemble(BriefDraft draft, BriefRequest request, LeadScoreResult formula,
        Guid briefId, DateTimeOffset generatedAt, string adminConsoleUrl)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(request);
        var session = request.Session;
        var body = MaskStrings(draft.Body).AsObject();
        body["brief_id"] = briefId.ToString("D");
        body["session_id"] = session.SessionId.ToString("D");
        body["generated_at"] = generatedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var buyer = Buyer(Take(body, "buyer") as JsonObject, request);
        body["buyer"] = buyer;
        if (request.Meeting is { } meeting)
        {
            buyer[BriefSchema.ParticipantsField] = Participants(meeting.Participants);
            body["meeting"] = Meeting(meeting);
        }

        body["qualification"] = Qualification(Take(body, "qualification") as JsonObject, request.Qualification);
        body["open_questions"] = OpenQuestions(Take(body, "open_questions") as JsonArray, request.OpenQuestions);
        if (body["language"]?.GetValue<string>() is not { Length: > 0 })
        {
            body["language"] = session.Language;
        }

        var modelScore = draft.FromModel ? Parse(body["lead_score"]?.GetValue<string>()) : null;
        var modelReasons = body["lead_score_reasons"] is JsonArray r ? r.Select(x => x?.GetValue<string>() ?? "").ToList() : null;
        var (score, reasons) = LeadScorer.Combine(formula, modelScore, modelReasons);
        body["lead_score"] = Wire(score);
        body["lead_score_reasons"] = new JsonArray([.. reasons.Select(x => (JsonNode)x)]);
        body["links"] = new JsonObject
        {
            ["recording"] = TranscriptSource.IsOwnRef(session.RecordingRef, session.TenantId, session.SessionId) ? session.RecordingRef : null,
            ["transcript"] = TranscriptSource.IsOwnRef(session.TranscriptRef, session.TenantId, session.SessionId) ? session.TranscriptRef : null,
            ["console"] = $"{adminConsoleUrl.TrimEnd('/')}/sessions/{session.SessionId:D}",
        };
        return (body, score);
    }

    public static string Wire(LeadScore score) => score switch
    {
        LeadScore.Hot => "hot",
        LeadScore.Warm => "warm",
        LeadScore.Cold => "cold",
        _ => "disqualified",
    };

    public static LeadScore? Parse(string? value) => value switch
    {
        "hot" => LeadScore.Hot,
        "warm" => LeadScore.Warm,
        "cold" => LeadScore.Cold,
        "disqualified" => LeadScore.Disqualified,
        _ => null,
    };

    private static JsonObject Buyer(JsonObject? fromModel, BriefRequest request)
    {
        var buyer = fromModel ?? [];
        var visitor = request.Session.Visitor;
        buyer["email_masked"] = PiiMask.Email(visitor?.Email);
        Fill(buyer, "name", visitor?.Name);
        Fill(buyer, "company", visitor?.Company);
        Fill(buyer, "role", visitor?.Role ?? Known(request.Qualification, "role"));
        return buyer;
    }

    /// <summary>brief.json <c>buyer.participants</c>: names (allowed), masked emails, talk time, turns, questions.</summary>
    private static JsonArray Participants(IReadOnlyList<ParticipantSummary> participants) =>
        new([.. participants.Select(p => (JsonNode)new JsonObject
        {
            ["name"] = UntrustedText.Safe(p.Name),
            ["email_masked"] = p.EmailMasked,
            ["is_host"] = p.IsHost,
            ["talk_time_s"] = p.TalkTimeSeconds,
            ["turns"] = p.Turns,
            ["questions"] = new JsonArray([.. p.Questions.Select(q => (JsonNode)UntrustedText.Safe(q))]),
        })]);

    private static JsonObject Meeting(MeetingSummary meeting) => new()
    {
        ["platform"] = meeting.Platform,
        ["outcome"] = meeting.Outcome,
        ["admitted"] = meeting.Admitted,
        ["in_call_s"] = meeting.InCallSeconds,
    };

    private static void Fill(JsonObject target, string key, string? value)
    {
        if (target[key]?.GetValue<string>() is not { Length: > 0 } && !string.IsNullOrWhiteSpace(value))
        {
            target[key] = UntrustedText.Safe(value);
        }
        else if (!target.ContainsKey(key))
        {
            target[key] = null;
        }
    }

    private static JsonObject Qualification(JsonObject? fromModel, IReadOnlyDictionary<string, string?> known)
    {
        var result = fromModel ?? [];
        foreach (var (key, value) in known)
        {
            if (result[key]?.GetValue<string>() is not { Length: > 0 } && !string.IsNullOrWhiteSpace(value))
            {
                result[key] = UntrustedText.Safe(value);
            }
        }

        return result;
    }

    private static JsonArray OpenQuestions(JsonArray? fromModel, IReadOnlyList<string> known)
    {
        var all = (fromModel ?? []).Select(q => q?.GetValue<string>()).Concat(known.Select(UntrustedText.Safe))
            .Where(q => !string.IsNullOrWhiteSpace(q)).Select(q => q!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxOpenQuestions);
        return new JsonArray([.. all.Select(q => (JsonNode)q)]);
    }

    /// <summary>Detaches a property so it can be edited and set again.</summary>
    private static JsonNode? Take(JsonObject body, string key) => body.Remove(key, out var node) ? node : null;

    private static string? Known(IReadOnlyDictionary<string, string?> qualification, string key) =>
        qualification.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    /// <summary>A copy of <paramref name="node"/> with every string value passed through <see cref="UntrustedText.Safe"/>.</summary>
    private static JsonNode MaskStrings(JsonNode node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, p.Value is null ? null : MaskStrings(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(item => item is null ? null : MaskStrings(item))]),
        JsonValue value when value.TryGetValue<string>(out var text) => JsonValue.Create(UntrustedText.Safe(text)),
        _ => node.DeepClone(),
    };
}
