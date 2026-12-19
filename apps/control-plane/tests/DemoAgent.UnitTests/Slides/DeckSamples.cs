using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace DemoAgent.UnitTests.Slides;

/// <summary>Sample decks built in code (ADR 0032): PDF pages of any size, PPTX with notes and hidden slides.</summary>
internal static class DeckSamples
{
    public static byte[] Pdf(double width, double height, params string[] pages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var text in pages)
        {
            var page = builder.AddPage(width, height);
            if (text.Length > 0)
            {
                page.AddText(text, 24, new PdfPoint(30, height - 60), font);
            }
        }

        return builder.Build();
    }

    public sealed record SlideSpec(string? Title, string Body, string? Notes = null, bool Hidden = false);

    public static byte[] Pptx(params SlideSpec[] slides)
    {
        using var stream = new MemoryStream();
        using (var document = PresentationDocument.Create(stream, DocumentFormat.OpenXml.PresentationDocumentType.Presentation))
        {
            var presentation = document.AddPresentationPart();
            presentation.Presentation = new Presentation();
            var ids = new SlideIdList();
            uint id = 256;
            var rel = 1;
            foreach (var spec in slides)
            {
                var relId = "rId" + rel++;
                var slidePart = presentation.AddNewPart<SlidePart>(relId);
                var tree = new ShapeTree();
                if (spec.Title is not null)
                {
                    tree.Append(TextShape(2, spec.Title, PlaceholderValues.Title));
                }

                tree.Append(TextShape(3, spec.Body, null));
                slidePart.Slide = new Slide(new CommonSlideData(tree));
                if (spec.Hidden)
                {
                    slidePart.Slide.Show = false;
                }

                if (spec.Notes is not null)
                {
                    var notes = slidePart.AddNewPart<NotesSlidePart>();
                    notes.NotesSlide = new NotesSlide(new CommonSlideData(new ShapeTree(
                        TextShape(4, "12", PlaceholderValues.SlideNumber),
                        TextShape(5, spec.Notes, PlaceholderValues.Body))));
                }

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
