extern alias ingestion;
using ingestion::DemoAgent.Ingestion;
using ingestion::DemoAgent.Ingestion.Slides;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace DemoAgent.UnitTests.Slides;

/// <summary>PDFium rendering (real library), slide text extraction and the LibreOffice adapter (ADR 0032).</summary>
#pragma warning disable CA1416 // test hosts are Windows and Linux
public sealed class SlideRenderingTests
{
    private static readonly SlideLimits Limits = new();

    [Theory]
    [InlineData(960, 540, 1280, 720, 0, 0)]
    [InlineData(595, 842, 509, 720, 385, 0)]
    [InlineData(1000, 200, 1280, 256, 0, 232)]
    [InlineData(0, 100, 1280, 720, 0, 0)]
    public void Fit_keeps_the_aspect_ratio_inside_the_frame(double w, double h, int fw, int fh, int left, int top) =>
        Assert.Equal((fw, fh, left, top), SlideSize.Fit(w, h));

    [Fact]
    public void Pdfium_renders_each_page_to_a_letterboxed_1280x720_png()
    {
        var pdf = DeckSamples.Pdf(595, 842, "Portrait page", "Second page");
        var renderer = new PdfiumSlideRenderer();

        Assert.Equal(2, renderer.PageCount(pdf));
        using var bitmap = SKBitmap.Decode(renderer.RenderPng(pdf, 1, default));
        Assert.Equal((1280, 720), (bitmap.Width, bitmap.Height));
        // Portrait A4 is pillarboxed: black bars left and right, the white page in the middle.
        Assert.Equal(SKColors.Black, bitmap.GetPixel(10, 360));
        Assert.Equal(SKColors.Black, bitmap.GetPixel(1270, 360));
        Assert.Equal(SKColors.White, bitmap.GetPixel(640, 700));
    }

    [Fact]
    public void Pdfium_reports_unreadable_pdfs_as_ingestion_errors()
    {
        var renderer = new PdfiumSlideRenderer();
        Assert.Throws<IngestionException>(() => renderer.PageCount("%PDF-1.7 garbage"u8.ToArray()));
        Assert.Throws<IngestionException>(() => renderer.RenderPng("%PDF-1.7 garbage"u8.ToArray(), 0, default));
        Assert.Throws<OperationCanceledException>(() => renderer.RenderPng([], 0, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Pptx_text_has_titles_bodies_and_notes_and_skips_hidden_slides()
    {
        var pptx = DeckSamples.Pptx(
            new DeckSamples.SlideSpec("Welcome", "Agenda for today", "Greet everyone and introduce the product."),
            new DeckSamples.SlideSpec("Hidden", "Backup slide", Hidden: true),
            new DeckSamples.SlideSpec(null, "Pricing starts at 10 seats"));

        var slides = new SlideTextExtractor(Limits).FromPptx(pptx, default);

        Assert.Equal(2, slides.Count);
        Assert.Equal(new SlideText("Welcome", "Agenda for today", "Greet everyone and introduce the product."), slides[0]);
        Assert.Null(slides[1].Title);
        Assert.Equal("Pricing starts at 10 seats", slides[1].Text);
        Assert.Equal(string.Empty, slides[1].Notes);
    }

    [Fact]
    public void Pptx_slides_beyond_the_limit_are_not_read()
    {
        var pptx = DeckSamples.Pptx([.. Enumerable.Range(1, 4).Select(i => new DeckSamples.SlideSpec($"S{i}", "body"))]);
        Assert.Equal(2, new SlideTextExtractor(Limits with { MaxSlides = 2 }).FromPptx(pptx, default).Count);
    }

    [Fact]
    public void Pdf_text_uses_the_first_line_as_title_and_survives_broken_files()
    {
        var extractor = new SlideTextExtractor(Limits with { MaxTextChars = 8 });
        var slides = extractor.FromPdf(DeckSamples.Pdf(960, 540, "Quarterly results", ""), 2, default);
        Assert.Equal("Quarterly results", slides[0].Title);
        Assert.Equal("Quarterl", slides[0].Text);
        Assert.Equal(SlideText.Empty, slides[1]);

        Assert.All(extractor.FromPdf("broken"u8.ToArray(), 3, default), s => Assert.Equal(SlideText.Empty, s));
    }

    [Fact]
    public async Task Soffice_missing_asks_for_a_pdf()
    {
        var converter = new SofficeDocumentConverter("soffice-missing-" + Guid.NewGuid().ToString("N")[..8], Limits,
            NullLogger<SofficeDocumentConverter>.Instance);
        var error = await Assert.ThrowsAsync<IngestionException>(() => converter.ConvertToPdfAsync([1, 2, 3], ".pptx", default));
        Assert.Equal(SofficeDocumentConverter.Unavailable, error.Message);
    }

    [Fact]
    public async Task Soffice_failure_exit_code_is_a_safe_conversion_error()
    {
        // `dotnet` stands in for a converter that starts but fails (unknown arguments, non-zero exit).
        var converter = new SofficeDocumentConverter("dotnet", Limits, NullLogger<SofficeDocumentConverter>.Instance);
        var error = await Assert.ThrowsAsync<IngestionException>(() => converter.ConvertToPdfAsync([1, 2, 3], ".pptx", default));
        Assert.Equal("The presentation could not be converted to PDF.", error.Message);
    }

    [Fact]
    public void Soffice_runs_headless_without_a_shell_with_a_private_profile()
    {
        var converter = new SofficeDocumentConverter("soffice", Limits, NullLogger<SofficeDocumentConverter>.Instance);
        var work = Path.Combine(Path.GetTempPath(), "deck-x");
        var info = converter.StartInfo(work, Path.Combine(work, "deck.pptx"));

        Assert.False(info.UseShellExecute);
        Assert.Equal("soffice", info.FileName);
        Assert.Contains("--headless", info.ArgumentList);
        Assert.Equal("pdf", info.ArgumentList[info.ArgumentList.IndexOf("--convert-to") + 1]);
        Assert.Contains(info.ArgumentList, a => a.StartsWith("-env:UserInstallation=file:", StringComparison.Ordinal));
        Assert.Equal(Path.Combine(work, "deck.pptx"), info.ArgumentList[^1]);
    }
}
#pragma warning restore CA1416
