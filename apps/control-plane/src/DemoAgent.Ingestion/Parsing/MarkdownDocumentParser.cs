using System.Text;
using System.Text.RegularExpressions;
using DemoAgent.Ingestion.Documents;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>
/// Markdown: ATX headings (<c># Title</c> to <c>###### </c>) start sections; fenced code is kept as text and never read
/// as headings; links and images keep their text only; emphasis markers are dropped. The first level-1 heading is the
/// title when the caller has none.
/// </summary>
internal static partial class MarkdownDocumentParser
{
    public static ParsedDocument Parse(string markdown, string uri, string? title)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var builder = new SectionBuilder();
        var paragraph = new StringBuilder();
        var inFence = false;
        string? firstHeading = null;
        foreach (var line in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            if (Fence().IsMatch(line))
            {
                inFence = !inFence;
                continue;
            }

            var heading = inFence ? null : Heading().Match(line);
            if (heading is { Success: true })
            {
                Flush(builder, paragraph);
                var text = Inline(heading.Groups["text"].Value);
                firstHeading ??= heading.Groups["level"].Length == 1 ? text : null;
                builder.Heading(heading.Groups["level"].Length, text);
            }
            else if (string.IsNullOrWhiteSpace(line) && !inFence)
            {
                Flush(builder, paragraph);
            }
            else
            {
                paragraph.Append(inFence ? line : Inline(line)).Append('\n');
            }
        }

        Flush(builder, paragraph);
        return new ParsedDocument(uri, title ?? firstHeading, builder.Build());
    }

    private static void Flush(SectionBuilder builder, StringBuilder paragraph)
    {
        builder.Paragraph(paragraph.ToString());
        paragraph.Clear();
    }

    /// <summary>Text of links and images, without emphasis or list/quote markers.</summary>
    private static string Inline(string line)
    {
        var text = Link().Replace(line, "$1");
        text = Marker().Replace(text, string.Empty);
        return Emphasis().Replace(text, string.Empty);
    }

    [GeneratedRegex(@"^\s{0,3}(```|~~~)", RegexOptions.CultureInvariant)]
    private static partial Regex Fence();

    [GeneratedRegex(@"^\s{0,3}(?<level>#{1,6})\s+(?<text>.*?)\s*#*\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Heading();

    [GeneratedRegex(@"!?\[([^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    [GeneratedRegex(@"^\s*(?:[-*+]|\d+[.)]|>)\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Marker();

    [GeneratedRegex(@"(\*\*|__|`)", RegexOptions.CultureInvariant)]
    private static partial Regex Emphasis();
}
