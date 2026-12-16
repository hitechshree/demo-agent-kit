using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.PostProcessing.Meetings;
using DemoAgent.PostProcessing.Sessions;
using DemoAgent.PostProcessing.Transcripts;
using DemoAgent.Shared.Security;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// The prompt variables of 05-prompts.md section 4. Personal data is minimised: the visitor's email is masked, the
/// transcript is masked for emails and phone numbers unless <see cref="BriefRequest.MaskTranscriptPii"/> is off, and
/// only tool names, qualification answers, bookings, hand-offs and open questions are listed from the events. Text that
/// people said, typed or chose cannot open or close the prompt's <c>untrusted_*</c> tags (ADR 0046).
/// </summary>
public static class BriefInputs
{
    public const int MaxTranscriptChars = 30_000;
    public const int MaxEventLines = 150;
    private const int MaxValueChars = 200;

    public static Dictionary<string, string> Variables(BriefRequest request, string schemaJson)
    {
        ArgumentNullException.ThrowIfNull(request);
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fields_json"] = FieldsJson(request.Session.QualificationFields),
            ["visitor_json"] = VisitorJson(request.Session),
            ["events_compact"] = UntrustedText.Neutralize(EventsCompact(request.Session.Events)),
            ["transcript_text"] = UntrustedText.Neutralize(TranscriptText(request)),
            ["brief_schema_json"] = schemaJson,
        };
        if (request.Meeting is { } meeting)
        {
            variables["meeting_json"] = MeetingJson(meeting);
            variables["participants_json"] = UntrustedText.Neutralize(ParticipantsJson(meeting.Participants));
        }

        return variables;
    }

    private static string TranscriptText(BriefRequest request)
    {
        if (request.Turns.Count == 0)
        {
            return "(no speech)";
        }

        var text = TranscriptCleaner.ToText(request.Turns, MaxTranscriptChars);
        return request.MaskTranscriptPii ? PiiMask.Text(text) : text;
    }

    /// <summary>Platform, outcome and time in the call (prompt v2).</summary>
    public static string MeetingJson(MeetingSummary meeting)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        return new JsonObject
        {
            ["platform"] = meeting.Platform,
            ["outcome"] = meeting.Outcome,
            ["admitted"] = meeting.Admitted,
            ["in_call_s"] = meeting.InCallSeconds,
        }.ToJsonString();
    }

    /// <summary>Names, host flags, talk time and turns (prompt v2). No emails: the model does not need them.</summary>
    public static string ParticipantsJson(IReadOnlyList<ParticipantSummary> participants) =>
        new JsonArray([.. (participants ?? []).Select(p => (JsonNode)new JsonObject
        {
            ["name"] = p.Name, ["is_host"] = p.IsHost, ["talk_time_s"] = p.TalkTimeSeconds, ["turns"] = p.Turns,
        })]).ToJsonString();

    public static string FieldsJson(IReadOnlyList<QualificationField> fields) =>
        new JsonArray([.. (fields ?? []).Select(f => (JsonNode)new JsonObject { ["key"] = f.Key, ["required"] = f.Required })]).ToJsonString();

    public static string VisitorJson(SessionContext session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var v = session.Visitor;
        return new JsonObject
        {
            ["name"] = v?.Name,
            ["email_masked"] = PiiMask.Email(v?.Email),
            ["company"] = v?.Company,
            ["role"] = v?.Role,
            ["channel"] = session.Channel,
            ["language"] = session.Language,
            ["duration_s"] = session.DurationSeconds,
            ["product"] = session.AppName,
        }.ToJsonString();
    }

    /// <summary>One short line per relevant event, oldest first, at most <see cref="MaxEventLines"/>.</summary>
    public static string EventsCompact(IReadOnlyList<StoredEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var lines = events.Select(Line).OfType<string>().ToList();
        if (lines.Count == 0)
        {
            return "(none)";
        }

        var sb = new StringBuilder();
        foreach (var line in lines.Take(MaxEventLines))
        {
            sb.Append('\n').Append(line);
        }

        if (lines.Count > MaxEventLines)
        {
            sb.Append(CultureInfo.InvariantCulture, $"\n[... {lines.Count - MaxEventLines} more events]");
        }

        return sb.ToString();
    }

    private static string? Line(StoredEvent e)
    {
        var at = e.Ts.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return e.Type switch
        {
            "tool.call" => $"{at} tool {Short(e.Text("tool"))}",
            "tool.result" when Bool(e, "ok") == false => $"{at} tool {Short(e.Text("tool"))} failed {Short(e.Text("error_code"))}",
            "guardrail.blocked" => $"{at} blocked action ({Short(e.Text("kind"))})",
            "playbook.finished" => $"{at} playbook finished ok={Bool(e, "ok")?.ToString().ToLowerInvariant() ?? "?"}",
            "qualification.recorded" => $"{at} qualification {Short(e.Text("field"))} = {Short(PiiMask.Text(e.Text("value") ?? ""))}",
            "open_question" => $"{at} open question: {Short(PiiMask.Text(e.Text("text") ?? ""))}",
            "lead.captured" => $"{at} lead captured, goal: {Short(PiiMask.Text(e.Text("goal") ?? ""))}",
            "booking.offered" => $"{at} booking offered",
            "booking.made" => $"{at} booking made",
            "handoff.requested" => $"{at} handoff requested: {Short(e.Text("reason"))}",
            "language.switched" => $"{at} language {Short(e.Text("from"))} -> {Short(e.Text("to"))}",
            "session.ended" => $"{at} session ended ({Short(e.Text("end_reason"))})",
            _ => null,
        };
    }

    private static bool? Bool(StoredEvent e, string key) =>
        e.Payload.ValueKind == JsonValueKind.Object && e.Payload.TryGetProperty(key, out var v)
            ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null }
            : null;

    private static string Short(string? value)
    {
        var text = (value ?? "?").ReplaceLineEndings(" ").Trim();
        return text.Length > MaxValueChars ? text[..MaxValueChars] + "..." : text;
    }
}
