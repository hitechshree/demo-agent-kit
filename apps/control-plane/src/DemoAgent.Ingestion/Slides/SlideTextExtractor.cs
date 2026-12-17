using DemoAgent.Ingestion.Documents;
using DemoAgent.Ingestion.Parsing;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using A = DocumentFormat.OpenXml.Drawing;

namespace DemoAgent.Ingestion.Slides;

/// <summary>
/// Slide title, text and speaker notes (ADR 0032). PPTX: from the package (title placeholder, other shapes, the notes
/// page's body placeholder), visible slides only, matching LibreOffice's PDF export which skips hidden slides. PDF:
/// the page text (PdfPig), its first line as the title, no notes.
/// </summary>
internal sealed class SlideTextExtractor(SlideLimits limits)
{
    private const int MaxPdfTitleChars = 120;

    public IReadOnlyList<SlideText> FromPdf(byte[] pdf, int pages, CancellationToken ct)
    {
        try
        {
            using var document = PdfDocument.Open(pdf);
            var count = Math.Min(pages, document.NumberOfPages);
            var slides = new List<SlideText>(count);
            for (var number = 1; number <= count; number++)
            {
                ct.ThrowIfCancellationRequested();
                var lines = TextDocumentParser.Paragraphs(ContentOrderTextExtractor.GetText(document.GetPage(number)))
                    .Select(SectionBuilder.Normalize).Where(l => l.Length > 0).ToList();
                var title = lines.Count > 0 ? Cap(lines[0], MaxPdfTitleChars) : null;
                slides.Add(new SlideText(title, Cap(string.Join('\n', lines), limits.MaxTextChars), string.Empty));
            }

            return slides;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Text is a bonus: images still render; the agent then has only the slide index.
            return [.. Enumerable.Repeat(SlideText.Empty, pages)];
        }
    }

    public IReadOnlyList<SlideText> FromPptx(byte[] pptx, CancellationToken ct)
    {
        OpenXmlLimits.CheckPackage(pptx);
        using var document = PresentationDocument.Open(new MemoryStream(pptx, writable: false), false, OpenXmlLimits.Settings);
        var part = document.PresentationPart;
        var slides = new List<SlideText>();
        foreach (var slideId in part?.Presentation?.SlideIdList?.Elements<SlideId>() ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (slides.Count >= limits.MaxSlides)
            {
                break;
            }

            if (slideId.RelationshipId?.Value is not { } rel || part!.GetPartById(rel) is not SlidePart slide
                || slide.Slide?.Show?.Value == false)
            {
                continue;
            }

            slides.Add(Read(slide));
        }

        return slides;
    }

    private SlideText Read(SlidePart slide)
    {
        var shapes = slide.Slide?.Descendants<Shape>().ToList() ?? [];
        var titleShape = shapes.FirstOrDefault(s => PlaceholderOf(s) is { } t && (t == PlaceholderValues.Title || t == PlaceholderValues.CenteredTitle));
        var title = SectionBuilder.Normalize(titleShape?.TextBody?.InnerText ?? string.Empty);
        var text = Paragraphs(shapes.Where(s => s != titleShape));
        var notesShapes = slide.NotesSlidePart?.NotesSlide?.Descendants<Shape>().Where(s => PlaceholderOf(s) == PlaceholderValues.Body)
            ?? [];
        return new SlideText(title.Length > 0 ? Cap(title, limits.MaxTitleChars) : null, Cap(text, limits.MaxTextChars),
            Cap(Paragraphs(notesShapes), limits.MaxTextChars));
    }

    private static PlaceholderValues? PlaceholderOf(Shape shape) =>
        shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value
        ?? (shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape is null ? null : PlaceholderValues.Body);

    private static string Paragraphs(IEnumerable<Shape> shapes) => string.Join('\n', shapes
        .SelectMany(s => s.Descendants<A.Paragraph>()).Select(p => SectionBuilder.Normalize(p.InnerText)).Where(p => p.Length > 0));

    private static string Cap(string text, int max) => text.Length > max ? text[..max] : text;
}
