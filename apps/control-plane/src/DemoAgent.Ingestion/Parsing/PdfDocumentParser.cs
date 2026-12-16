using System.Globalization;
using DemoAgent.Ingestion.Documents;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>PDF text with PdfPig, one section per page (<c>Page N</c>), at most <see cref="MaxPages"/> pages.</summary>
internal static class PdfDocumentParser
{
    public const int MaxPages = 2000;

    public static ParsedDocument Parse(byte[] bytes, string uri, string? title, CancellationToken ct)
    {
        using var pdf = PdfDocument.Open(bytes);
        var builder = new SectionBuilder();
        var pages = Math.Min(pdf.NumberOfPages, MaxPages);
        for (var number = 1; number <= pages && !builder.IsFull; number++)
        {
            ct.ThrowIfCancellationRequested();
            var page = pdf.GetPage(number);
            builder.Section(string.Create(CultureInfo.InvariantCulture, $"Page {number}"));
            foreach (var paragraph in TextDocumentParser.Paragraphs(ContentOrderTextExtractor.GetText(page)))
            {
                builder.Paragraph(paragraph);
            }
        }

        var documentTitle = pdf.Information.Title is { Length: > 0 } t ? SectionBuilder.Normalize(t) : null;
        return new ParsedDocument(uri, documentTitle is { Length: > 0 } ? documentTitle : title, builder.Build());
    }
}
