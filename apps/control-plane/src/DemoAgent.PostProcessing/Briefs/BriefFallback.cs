using System.Globalization;
using System.Text.Json.Nodes;
using DemoAgent.PostProcessing.Meetings;

namespace DemoAgent.PostProcessing.Briefs;

/// <summary>
/// A brief built from facts only, when the buyer never spoke or the model gave no valid brief after one retry
/// (ADR 0019): the buyer's questions (lines ending in "?"), what the worker recorded, and the formula's score.
/// Sales still gets a brief; the console shows <c>model = fallback</c>.
/// </summary>
public static class BriefFallback
{
    public const string ModelName = "fallback";
    public const string NoSpeechReason = "no buyer speech";
    private const int MaxQuestions = 10;
    private const int MaxSummaryChars = 1200;

    public static JsonObject Build(BriefRequest request, string reason)
    {
        ArgumentNullException.ThrowIfNull(request);
        var session = request.Session;
        var minutes = (session.DurationSeconds ?? 0) / 60;
        var summary = request.Meeting is { } meeting ? MeetingSummaryText(meeting, request, reason)
            : request.BuyerTurns == 0
            ? $"The buyer did not speak during this {minutes}-minute {session.Channel} session."
            : string.Create(CultureInfo.InvariantCulture,
                $"Automatic summary unavailable ({reason}). The buyer spoke {request.BuyerTurns} times during a {minutes}-minute {session.Channel} demo of {session.AppName}; see the transcript in the console.");
        var asked = request.Meeting is { } m
            ? m.Participants.SelectMany(p => p.Questions)
            : request.Turns.Where(t => t.IsBuyer && t.Text.EndsWith('?')).Select(t => t.Text);
        var questions = asked.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(text => (JsonNode)new JsonObject { ["text"] = text, ["answered"] = false })
            .Take(MaxQuestions);
        var qualification = new JsonObject();
        foreach (var (key, value) in request.Qualification)
        {
            qualification[key] = value;
        }

        return new JsonObject
        {
            ["buyer"] = new JsonObject(),
            ["summary"] = summary.Length > MaxSummaryChars ? summary[..MaxSummaryChars] : summary,
            ["use_case"] = "Unknown",
            ["features_viewed"] = new JsonArray(),
            ["questions"] = new JsonArray([.. questions]),
            ["objections"] = new JsonArray(),
            ["qualification"] = qualification,
            ["lead_score"] = "cold",
            ["lead_score_reasons"] = new JsonArray(),
            ["follow_up_question"] = null,
            ["next_step"] = null,
            ["open_questions"] = new JsonArray(),
            ["language"] = session.Language,
        };
    }

    /// <summary>The fallback summary of a meeting session: what happened to the agent, then who spoke.</summary>
    internal static string MeetingSummaryText(MeetingSummary meeting, BriefRequest request, string reason)
    {
        var platform = meeting.Platform is { Length: > 0 } p ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(p) + " " : "";
        var opening = meeting.Outcome switch
        {
            MeetingOutcomes.WaitingRoomTimeout =>
                $"The agent waited in the {platform}meeting's waiting room and was not admitted before the timeout; no demo took place.",
            MeetingOutcomes.RemovedByHost => meeting.Admitted
                ? $"The host removed the agent from the {platform}meeting after {Minutes(meeting.InCallSeconds)}."
                : $"The host removed the agent from the {platform}meeting before it was admitted; no demo took place.",
            MeetingOutcomes.NotAdmitted => $"The agent was not admitted to the {platform}meeting; no demo took place.",
            MeetingOutcomes.BotFailed => $"The agent could not join the {platform}meeting; no demo took place.",
            _ => $"The agent demoed {request.Session.AppName} in a {platform}meeting for {Minutes(meeting.InCallSeconds ?? request.Session.DurationSeconds)}.",
        };
        var speakers = meeting.Participants.Count(x => x.Turns > 0);
        var detail = request.BuyerTurns == 0
            ? " No participant spoke to the agent."
            : string.Create(CultureInfo.InvariantCulture,
                $" {speakers} participant(s) spoke {request.BuyerTurns} times. Automatic summary unavailable ({reason}); see the transcript in the console.");
        return opening + detail;
    }

    private static string Minutes(int? seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"{(seconds ?? 0) / 60} min");
}
