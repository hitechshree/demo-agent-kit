using System.Text.RegularExpressions;
using DemoAgent.Ingestion.Documents;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>
/// DOCX with the Open XML SDK: paragraphs in body order (table cells included); <c>Heading1</c>-<c>Heading6</c> and
/// <c>Title</c> paragraph styles start sections. Parts larger than <see cref="OpenXmlLimits.MaxCharactersInPart"/>
/// are refused (zip bombs).
/// </summary>
internal static partial class WordDocumentParser
{
    public static ParsedDocument Parse(Stream stream, string uri, string? title, CancellationToken ct)
    {
        using var document = WordprocessingDocument.Open(stream, false, OpenXmlLimits.Settings);
        var body = document.MainDocumentPart?.Document?.Body;
        var builder = new SectionBuilder();
        string? docTitle = null;
        foreach (var paragraph in body?.Descendants<Paragraph>() ?? [])
        {
            ct.ThrowIfCancellationRequested();
            var text = paragraph.InnerText;
            var style = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? string.Empty;
            if (style.Equals("Title", StringComparison.OrdinalIgnoreCase))
            {
                docTitle ??= SectionBuilder.Normalize(text);
                continue;
            }

            var heading = HeadingStyle().Match(style);
            if (heading.Success)
            {
                builder.Heading(heading.Groups[1].Value[0] - '0', text);
            }
            else
            {
                builder.Paragraph(text);
            }

            if (builder.IsFull)
            {
                break;
            }
        }

        var packageTitle = document.PackageProperties.Title;
        return new ParsedDocument(uri, docTitle is { Length: > 0 } ? docTitle
            : packageTitle is { Length: > 0 } ? SectionBuilder.Normalize(packageTitle) : title, builder.Build());
    }

    [GeneratedRegex("^Heading([1-6])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HeadingStyle();
}
