using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DemoAgent.Ingestion.Documents;

namespace DemoAgent.Ingestion.Chunking;

/// <summary>
/// Heading-aware chunking (task 1.8): chunks never cross a section (heading) boundary; within a section paragraphs and
/// sentences are packed up to <see cref="TargetTokens"/> and each next chunk repeats the last
/// <see cref="OverlapTokens"/> tokens of the previous one. Sentences longer than the target are split by words.
/// </summary>
internal sealed partial class Chunker(int targetTokens = Chunker.DefaultTarget, int overlapTokens = Chunker.DefaultOverlap)
{
    public const int DefaultTarget = 500;
    public const int DefaultOverlap = 50;

    public int TargetTokens { get; } = targetTokens > 0 ? targetTokens : throw new ArgumentOutOfRangeException(nameof(targetTokens));

    public int OverlapTokens { get; } = overlapTokens >= 0 && overlapTokens < targetTokens
        ? overlapTokens
        : throw new ArgumentOutOfRangeException(nameof(overlapTokens));

    public IEnumerable<ChunkText> Chunk(ParsedDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        foreach (var section in document.Sections)
        {
            foreach (var text in Split(section.Text))
            {
                yield return new ChunkText(document.Uri, document.Title, section.HeadingPath, text, TokenEstimator.Count(text),
                    LanguageTagger.Tag(text), Hash(text));
            }
        }
    }

    /// <summary>The section's text as chunk texts of about <see cref="TargetTokens"/> tokens.</summary>
    public IEnumerable<string> Split(string text)
    {
        var current = new List<string>();
        var tokens = 0;
        var hasNew = false;
        foreach (var (unit, unitTokens) in Units(text))
        {
            if (unitTokens == 0)
            {
                current.Add(unit); // paragraph break: kept, but not new content on its own
                continue;
            }

            if (tokens + unitTokens > TargetTokens && hasNew)
            {
                yield return Join(current);
                current = Tail(current);
                tokens = current.Sum(TokenEstimator.Count);
                hasNew = false;
            }

            current.Add(unit);
            tokens += unitTokens;
            hasNew = true;
        }

        if (hasNew)
        {
            yield return Join(current);
        }
    }

    public static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Sentences (paragraph breaks kept as a "\n\n" marker unit), long ones cut into word windows.</summary>
    private IEnumerable<(string Unit, int Tokens)> Units(string text)
    {
        var first = true;
        foreach (var paragraph in text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!first)
            {
                yield return ("\n\n", 0);
            }

            first = false;
            foreach (var sentence in SentenceEnd().Split(paragraph).Where(s => s.Length > 0))
            {
                var count = TokenEstimator.Count(sentence);
                if (count <= TargetTokens)
                {
                    yield return (sentence, count);
                    continue;
                }

                foreach (var window in Windows(sentence))
                {
                    yield return window;
                }
            }
        }
    }

    private IEnumerable<(string, int)> Windows(string sentence)
    {
        var words = new List<string>();
        var tokens = 0;
        foreach (var word in sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var count = TokenEstimator.Word(word);
            if (tokens + count > TargetTokens - OverlapTokens && words.Count > 0)
            {
                yield return (string.Join(' ', words), tokens);
                words.Clear();
                tokens = 0;
            }

            words.Add(word);
            tokens += count;
        }

        if (words.Count > 0)
        {
            yield return (string.Join(' ', words), tokens);
        }
    }

    /// <summary>The last words of a chunk worth about <see cref="OverlapTokens"/> tokens, as one unit.</summary>
    private List<string> Tail(List<string> units)
    {
        if (OverlapTokens == 0)
        {
            return [];
        }

        var words = Join(units).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var taken = new List<string>();
        var tokens = 0;
        for (var i = words.Length - 1; i >= 0 && tokens < OverlapTokens; i--)
        {
            taken.Add(words[i]);
            tokens += TokenEstimator.Word(words[i]);
        }

        taken.Reverse();
        return taken.Count == 0 ? [] : [string.Join(' ', taken)];
    }

    private static string Join(List<string> units)
    {
        var builder = new StringBuilder();
        foreach (var unit in units)
        {
            if (unit == "\n\n")
            {
                if (builder.Length > 0)
                {
                    builder.Append("\n\n");
                }

                continue;
            }

            if (builder.Length > 0 && builder[^1] != '\n')
            {
                builder.Append(' ');
            }

            builder.Append(unit);
        }

        return builder.ToString().Trim();
    }

    [GeneratedRegex(@"(?<=[.!?।])\s+", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceEnd();
}
