using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace DemoAgent.UnitTests.Ingestion;

/// <summary>
/// Small binary sample documents built in code (no third-party content): the text fixtures live in
/// <c>tests/data/knowledge</c>.
/// </summary>
internal static class SampleDocuments
{
    public static string DataPath(params string[] parts) =>
        Path.Combine([AppContext.BaseDirectory, "data", "knowledge", .. parts]);

    public static byte[] Pdf(params string[] pages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var text in pages)
        {
            var page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
            page.AddText(text, 12, new PdfPoint(25, 700), font);
        }

        return builder.Build();
    }

    public static byte[] Docx(params (string? Style, string Text)[] paragraphs)
    {
        using var stream = new MemoryStream();
        using (var document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            var main = document.AddMainDocumentPart();
            main.Document = new Document(new Body(paragraphs.Select(p =>
            {
                var paragraph = new W.Paragraph(new W.Run(new W.Text(p.Text)));
                if (p.Style is not null)
                {
                    paragraph.PrependChild(new ParagraphProperties(new ParagraphStyleId { Val = p.Style }));
                }

                return (OpenXmlElement)paragraph;
            })));
        }

        return stream.ToArray();
    }

    public static byte[] Pptx(params (string? Title, string Body)[] slides)
    {
        using var stream = new MemoryStream();
        using (var document = PresentationDocument.Create(stream, PresentationDocumentType.Presentation))
        {
            var presentation = document.AddPresentationPart();
            presentation.Presentation = new Presentation();
            var ids = new SlideIdList();
            uint id = 256;
            var rel = 1;
            foreach (var (title, body) in slides)
            {
                var relId = "rId" + rel++;
                var slidePart = presentation.AddNewPart<SlidePart>(relId);
                var tree = new ShapeTree();
                if (title is not null)
                {
                    tree.Append(TextShape(2, title, PlaceholderValues.Title));
                }

                tree.Append(TextShape(3, body, null));
                slidePart.Slide = new Slide(new CommonSlideData(tree));
                ids.Append(new SlideId { Id = id++, RelationshipId = relId });
            }

            presentation.Presentation.SlideIdList = ids;
        }

        return stream.ToArray();
    }

    private static P.Shape TextShape(uint id, string text, PlaceholderValues? placeholder)
    {
        var app = new ApplicationNonVisualDrawingProperties();
        if (placeholder is { } type)
        {
            app.Append(new PlaceholderShape { Type = type });
        }

        return new P.Shape(
            new P.NonVisualShapeProperties(new P.NonVisualDrawingProperties { Id = id, Name = "Shape " + id },
                new P.NonVisualShapeDrawingProperties(), app),
            new P.ShapeProperties(),
            new P.TextBody(new A.BodyProperties(), new A.Paragraph(new A.Run(new A.Text(text)))));
    }
}
