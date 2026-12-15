using System.Text;
using System.Text.RegularExpressions;

namespace DemoAgent.PostProcessing.Transcripts;

/// <summary>
/// Turns raw final utterances into a readable transcript (ADR 0019): whitespace normalised, empty and system lines
/// dropped, the agent's interrupted replies cut to what was actually spoken, exact STT repeats removed, and
/// consecutive fragments of one speaker merged when they share a turn id or follow within <see cref="MergeGap"/>.
/// Every turn gets a speaker label.
/// </summary>
public static partial class TranscriptCleaner
{
    public const string VisitorActor = "visitor";
    public const string ParticipantActor = "participant";
    public const string AgentActor = "agent";
    public static readonly TimeSpan MergeGap = TimeSpan.FromSeconds(4);
    private const int MaxTurnChars = 4000;

    public static IReadOnlyList<TranscriptTurn> Clean(IEnumerable<RawUtterance> utterances, IEnumerable<Interruption> interruptions,
        SpeakerLabels labels)
    {
        ArgumentNullException.ThrowIfNull(utterances);
        ArgumentNullException.ThrowIfNull(labels);
        var cuts = (interruptions ?? []).GroupBy(i => i.TurnId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Min(i => i.SpokenChars), StringComparer.Ordinal);
        var turns = new List<(TranscriptTurn Turn, string? TurnId)>();
        foreach (var u in utterances.OrderBy(u => u.Ts))
        {
            if (u.Actor is not (VisitorActor or ParticipantActor or AgentActor))
            {
                continue;
            }

            var text = Normalize(Spoken(u, cuts));
            if (text.Length == 0)
            {
                continue;
            }

            var speaker = Label(u, labels);
            if (turns.Count > 0 && turns[^1] is var (last, lastTurnId) && last.Speaker == speaker && last.Actor == u.Actor
                && (SameTurn(lastTurnId, u.TurnId) || u.Ts - last.Ts <= MergeGap))
            {
                turns[^1] = (last with { Ts = u.Ts, Text = Merge(last.Text, text) }, u.TurnId ?? lastTurnId);
                continue;
            }

            turns.Add((new TranscriptTurn(u.Ts, u.Actor, speaker, text), u.TurnId));
        }

        return [.. turns.Select(t => t.Turn)];
    }

    /// <summary>The transcript as prompt text, one <c>Speaker: text</c> line per turn, cut in the middle past <paramref name="maxChars"/>.</summary>
    public static string ToText(IReadOnlyList<TranscriptTurn> turns, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(turns);
        var lines = turns.Select(t => $"{t.Speaker}{(t.IsBuyer ? " (buyer)" : "")}: {t.Text}").ToList();
        var total = lines.Sum(l => l.Length + 1);
        if (total <= maxChars)
        {
            return string.Join('\n', lines);
        }

        var head = new List<string>();
        var tail = new List<string>();
        var budget = maxChars / 2;
        for (int i = 0, used = 0; i < lines.Count && used + lines[i].Length < budget; used += lines[i].Length + 1, i++)
        {
            head.Add(lines[i]);
        }

        for (int i = lines.Count - 1, used = 0; i >= head.Count && used + lines[i].Length < budget; used += lines[i].Length + 1, i--)
        {
            tail.Insert(0, lines[i]);
        }

        return string.Join('\n', head.Append($"[... {lines.Count - head.Count - tail.Count} turns omitted ...]").Concat(tail));
    }

    private static string Spoken(RawUtterance u, Dictionary<string, int> cuts)
    {
        if (u.Actor != AgentActor || u.TurnId is null || !cuts.TryGetValue(u.TurnId, out var spoken)
            || spoken < 0 || spoken >= u.Text.Length)
        {
            return u.Text;
        }

        return spoken == 0 ? "" : u.Text[..spoken].TrimEnd() + " [interrupted]";
    }

    private static string Label(RawUtterance u, SpeakerLabels labels) => u.Actor switch
    {
        AgentActor => labels.AgentName,
        VisitorActor => Clean(labels.VisitorName) ?? Clean(u.SpeakerName) ?? "Buyer",
        _ => Clean(u.SpeakerName) ?? "Participant",
    };

    private static string? Clean(string? name)
    {
        var normalized = Normalize(name ?? "");
        return normalized.Length == 0 ? null : normalized.Length > 60 ? normalized[..60] : normalized;
    }

    private static bool SameTurn(string? a, string? b) => a is not null && b is not null && string.Equals(a, b, StringComparison.Ordinal);

    private static string Merge(string previous, string next)
    {
        if (previous.EndsWith(next, StringComparison.OrdinalIgnoreCase))
        {
            return previous;
        }

        var merged = new StringBuilder(previous);
        if (!EndsSentence(previous))
        {
            merged.Append(next.Length > 0 && char.IsUpper(next[0]) ? ". " : " ");
        }
        else
        {
            merged.Append(' ');
        }

        merged.Append(next);
        return merged.Length > MaxTurnChars ? merged.ToString(0, MaxTurnChars) : merged.ToString();
    }

    private static bool EndsSentence(string text) => text.Length > 0 && text[^1] is '.' or '?' or '!' or ',' or ';' or ':' or '।';

    private static string Normalize(string text)
    {
        var collapsed = Whitespace().Replace(text, " ").Trim();
        return collapsed.Length > MaxTurnChars ? collapsed[..MaxTurnChars] : collapsed;
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
