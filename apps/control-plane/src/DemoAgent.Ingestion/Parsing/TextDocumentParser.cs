using DemoAgent.Ingestion.Documents;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>Plain text: one section, paragraphs split on blank lines.</summary>
internal static class TextDocumentParser
{
    public static ParsedDocument Parse(string text, string uri, string? title)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new SectionBuilder();
        foreach (var paragraph in Paragraphs(text))
        {
            builder.Paragraph(paragraph);
        }

        return new ParsedDocument(uri, title, builder.Build());
    }

    public static IEnumerable<string> Paragraphs(string text) =>
        text.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
