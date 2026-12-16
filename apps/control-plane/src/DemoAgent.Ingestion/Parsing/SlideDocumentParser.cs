using System.Globalization;
using DemoAgent.Ingestion.Documents;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using A = DocumentFormat.OpenXml.Drawing;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>
/// PPTX with the Open XML SDK: one section per slide in presentation order, headed by the slide's title placeholder
/// (or <c>Slide N</c>); every other text paragraph of the slide and its notes is body text.
/// </summary>
internal static class SlideDocumentParser
{
    public static ParsedDocument Parse(Stream stream, string uri, string? title, CancellationToken ct)
    {
        using var document = PresentationDocument.Open(stream, false, OpenXmlLimits.Settings);
        var part = document.PresentationPart;
        var builder = new SectionBuilder();
        var number = 0;
        foreach (var slideId in part?.Presentation?.SlideIdList?.Elements<SlideId>() ?? [])
        {
            if (builder.IsFull)
            {
                break;
            }

            ct.ThrowIfCancellationRequested();
            number++;
            if (slideId.RelationshipId?.Value is not { } rel || part!.GetPartById(rel) is not SlidePart slide)
            {
                continue;
            }

            var shapes = slide.Slide?.Descendants<Shape>().ToList() ?? [];
            var titleShape = shapes.FirstOrDefault(IsTitle);
            var slideTitle = SectionBuilder.Normalize(titleShape?.TextBody?.InnerText ?? string.Empty);
            builder.Section(slideTitle.Length > 0 ? slideTitle : string.Create(CultureInfo.InvariantCulture, $"Slide {number}"));
            foreach (var shape in shapes.Where(s => s != titleShape))
            {
                foreach (var paragraph in shape.Descendants<A.Paragraph>())
                {
                    builder.Paragraph(paragraph.InnerText);
                }
            }

            foreach (var paragraph in slide.NotesSlidePart?.NotesSlide?.Descendants<A.Paragraph>() ?? [])
            {
                builder.Paragraph(paragraph.InnerText);
            }
        }

        var packageTitle = document.PackageProperties.Title;
        return new ParsedDocument(uri, packageTitle is { Length: > 0 } ? SectionBuilder.Normalize(packageTitle) : title,
            builder.Build());
    }

    private static bool IsTitle(Shape shape)
    {
        var type = shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value;
        return type == PlaceholderValues.Title || type == PlaceholderValues.CenteredTitle;
    }
}
