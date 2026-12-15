using System.Globalization;
using System.Text.Json.Nodes;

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
        var summary = request.BuyerTurns == 0
            ? $"The buyer did not speak during this {minutes}-minute {session.Channel} session."
            : string.Create(CultureInfo.InvariantCulture,
                $"Automatic summary unavailable ({reason}). The buyer spoke {request.BuyerTurns} times during a {minutes}-minute {session.Channel} demo of {session.AppName}; see the transcript in the console.");
        var questions = request.Turns.Where(t => t.IsBuyer && t.Text.EndsWith('?'))
            .Select(t => (JsonNode)new JsonObject { ["text"] = t.Text, ["answered"] = false })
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
}
