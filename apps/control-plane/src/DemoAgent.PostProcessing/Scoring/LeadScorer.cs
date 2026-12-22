using System.Globalization;
using System.Text.RegularExpressions;
using DemoAgent.Shared.Contracts;

namespace DemoAgent.PostProcessing.Scoring;

/// <summary>
/// The documented lead-score formula of ADR 0019. Points:
/// qualification answers 10 per required and 5 per optional field (max 30); timeline within 3 months +20; asked about
/// pricing or contract +15; booked a call +25; buyer turns 2-4 +5, 5-9 +10, 10+ +15; duration 5-10 min +5, 10+ min +10.
/// Bands: hot at 60+ points and at least one buying signal (timeline, pricing, booking), warm at 30+, else cold.
/// A session where the buyer never spoke is cold. The model's <c>disqualified</c> verdict overrides the band
/// (<see cref="Combine"/>), since no count can see "explicitly no fit". Answers only the model reported count for at
/// most <see cref="MaxModelOnlyPoints"/> points and a model-only timeline is neither points nor a buying signal, so text
/// that steers the model cannot lift the band (ADR 0046).
/// </summary>
public static partial class LeadScorer
{
    public const int HotPoints = 60;
    public const int WarmPoints = 30;
    public const int MaxModelOnlyPoints = 10;
    private const int MaxQualificationPoints = 30;

    public static LeadScoreResult Score(LeadSignals signals)
    {
        ArgumentNullException.ThrowIfNull(signals);
        var reasons = new List<string>();
        var points = 0;

        var modelOnly = signals.ModelOnlyAnswers ?? new HashSet<string>();
        var answered = signals.Fields.Where(f => Answered(signals.Qualification, f.Key)).ToList();
        var recordedPoints = answered.Where(f => !modelOnly.Contains(f.Key)).Sum(f => f.Required ? 10 : 5);
        var modelPoints = Math.Min(MaxModelOnlyPoints, answered.Where(f => modelOnly.Contains(f.Key)).Sum(f => f.Required ? 10 : 5));
        points += Math.Min(MaxQualificationPoints, recordedPoints + modelPoints);
        var timeline = !modelOnly.Contains("timeline") && Value(signals.Qualification, "timeline") is { } t && IsNearTerm(t);
        points += timeline ? 20 : 0;
        points += signals.AskedPricing ? 15 : 0;
        points += signals.BookedCall ? 25 : 0;
        points += signals.BuyerTurns switch { >= 10 => 15, >= 5 => 10, >= 2 => 5, _ => 0 };
        points += signals.DurationSeconds switch { >= 600 => 10, >= 300 => 5, _ => 0 };

        if (signals.BookedCall)
        {
            reasons.Add("Booked a follow-up call");
        }

        if (timeline)
        {
            reasons.Add("Timeline within 3 months");
        }

        if (signals.AskedPricing)
        {
            reasons.Add("Asked about pricing or contract");
        }

        if (signals.Fields.Count > 0)
        {
            reasons.Add(string.Create(CultureInfo.InvariantCulture,
                $"{answered.Count} of {signals.Fields.Count} qualification questions answered"));
        }

        reasons.Add(string.Create(CultureInfo.InvariantCulture,
            $"{signals.BuyerTurns} buyer turns in {Math.Max(0, signals.DurationSeconds) / 60} min"));

        var buyingSignal = timeline || signals.AskedPricing || signals.BookedCall;
        var band = signals.BuyerTurns == 0 ? LeadScore.Cold
            : points >= HotPoints && buyingSignal ? LeadScore.Hot
            : points >= WarmPoints ? LeadScore.Warm
            : LeadScore.Cold;
        return new LeadScoreResult(points, band, [.. reasons.Take(4)]);
    }

    /// <summary>
    /// Final score and reasons: the formula's band, except that the model's <c>disqualified</c> stands. The model's
    /// reasons are kept when it reached the same band, otherwise the formula's reasons are used.
    /// </summary>
    public static (LeadScore Score, IReadOnlyList<string> Reasons) Combine(LeadScoreResult formula, LeadScore? model,
        IReadOnlyList<string>? modelReasons)
    {
        ArgumentNullException.ThrowIfNull(formula);
        var reasons = modelReasons?.Where(r => !string.IsNullOrWhiteSpace(r)).Take(4).ToList() ?? [];
        if (model == LeadScore.Disqualified)
        {
            return (LeadScore.Disqualified, reasons.Count > 0 ? reasons : ["Model judged the buyer explicitly not a fit"]);
        }

        return model == formula.Band && reasons.Count > 0 ? (formula.Band, reasons) : (formula.Band, formula.Reasons);
    }

    /// <summary>True for answers like "this quarter", "next month", "in 6 weeks", "ASAP", "within 2 months".</summary>
    public static bool IsNearTerm(string timeline)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        var text = timeline.ToLowerInvariant();
        if (NearTerm().IsMatch(text))
        {
            return true;
        }

        var match = Amount().Match(text);
        if (!match.Success)
        {
            return false;
        }

        var n = Number(match.Groups[1].Value);
        return match.Groups[2].Value.StartsWith("day", StringComparison.Ordinal) ? n <= 90
            : match.Groups[2].Value.StartsWith("week", StringComparison.Ordinal) ? n <= 13
            : n <= 3;
    }

    /// <summary>True when buyer text asks about price, cost, quotes, licences, seats or contracts.</summary>
    public static bool MentionsPricing(string text) => Pricing().IsMatch(text ?? "");

    private static bool Answered(IReadOnlyDictionary<string, string?> qualification, string key) => Value(qualification, key) is not null;

    private static string? Value(IReadOnlyDictionary<string, string?> qualification, string key) =>
        qualification.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)
        && !v.Trim().Equals("null", StringComparison.OrdinalIgnoreCase) && !v.Trim().Equals("unknown", StringComparison.OrdinalIgnoreCase)
            ? v
            : null;

    private static int Number(string value) => value switch
    {
        "one" or "a" or "an" => 1,
        "two" => 2,
        "three" => 3,
        "four" => 4,
        "six" => 6,
        _ => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue,
    };

    [GeneratedRegex(@"\b(asap|as soon as possible|immediately|right away|urgent(ly)?|this (week|month|quarter)|next (week|month)|end of (the )?month)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex NearTerm();

    [GeneratedRegex(@"\b(\d{1,3}|one|two|three|four|six|a|an)\s*(days?|weeks?|months?)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Amount();

    [GeneratedRegex(@"\b(price|prices|pricing|cost|costs|quote|quotation|licen[cs]es?|per seat|seats|contract|subscription fee|how much)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Pricing();
}
