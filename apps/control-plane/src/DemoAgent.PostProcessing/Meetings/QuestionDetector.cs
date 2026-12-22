using System.Text.RegularExpressions;
using DemoAgent.Shared.Security;

namespace DemoAgent.PostProcessing.Meetings;

/// <summary>
/// The "question" heuristic for participants (ADR 0035). An utterance is split into sentences; a sentence is a question
/// when it ends with a question mark (<c>?</c>, <c>？</c>, <c>؟</c>), or when it has no end punctuation at all (STT
/// often leaves none) and its first word, after an optional address ("Ava, ...") and fillers ("so", "and", "okay",
/// ...), is an English interrogative or auxiliary ("what", "how", "can", "does", ...). A sentence ending in "." or "!"
/// is not a question. Questions need at least two words, tag questions ("right?", "okay?") are dropped, and each is
/// capped at 300 characters and masked (hard rule 12).
/// </summary>
public static partial class QuestionDetector
{
    public const int MaxQuestionChars = 300;

    private static readonly HashSet<string> Interrogatives = new(StringComparer.OrdinalIgnoreCase)
    {
        "what", "what's", "whats", "how", "how's", "why", "when", "where", "where's", "who", "who's", "whom", "whose", "which",
        "can", "could", "do", "does", "did", "is", "are", "was", "were", "will", "would", "should", "shall", "may", "might",
        "have", "has", "had", "any", "isn't", "aren't", "don't", "doesn't", "didn't", "can't", "won't", "wouldn't",
    };

    private static readonly HashSet<string> Fillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "so", "and", "but", "okay", "ok", "also", "um", "uh", "hey", "hi", "well", "then", "sorry", "right", "yeah",
    };

    private static readonly HashSet<string> Tags = new(StringComparer.OrdinalIgnoreCase)
    {
        "right", "okay", "ok", "really", "yes", "no", "you know", "isn't it", "is it", "sorry", "huh", "what", "pardon",
        "make sense", "does that make sense", "got it", "can you hear me",
    };

    /// <summary>The questions in one utterance, in order. <paramref name="agentName"/> is stripped as an address.</summary>
    public static IEnumerable<string> Questions(string text, string? agentName)
    {
        foreach (var raw in SentenceBreak().Split(text ?? ""))
        {
            var sentence = Whitespace().Replace(raw, " ").Trim();
            if (sentence.Length == 0 || !IsQuestion(sentence, agentName))
            {
                continue;
            }

            var masked = PiiMask.Text(sentence);
            yield return masked.Length > MaxQuestionChars ? masked[..MaxQuestionChars] : masked;
        }
    }

    public static bool IsQuestion(string sentence, string? agentName)
    {
        var words = Words(sentence);
        if (words.Count < 2 || Tags.Contains(string.Join(' ', words)))
        {
            return false;
        }

        var last = sentence[^1];
        if (last is '?' or '？' or '؟')
        {
            return true;
        }

        if (last is '.' or '!' or '。' or '।')
        {
            return false;
        }

        var first = words.FirstOrDefault(w => !Fillers.Contains(w)
            && !(agentName is { Length: > 0 } && string.Equals(w, agentName, StringComparison.OrdinalIgnoreCase)));
        return first is not null && Interrogatives.Contains(first);
    }

    private static List<string> Words(string sentence) =>
        [.. Word().Matches(sentence).Select(m => m.Value.ToLowerInvariant())];

    [GeneratedRegex(@"(?<=[.!?？؟。।])\s+", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"[\p{L}\p{N}']+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();
}
