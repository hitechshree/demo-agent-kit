namespace DemoAgent.Ingestion.Slides;

/// <summary>Renders PDF pages to 1280x720 PNG slides (PDFium via PDFtoImage in production; ADR 0032).</summary>
public interface ISlideRenderer
{
    /// <summary>Number of pages; throws <see cref="IngestionException"/> when the PDF cannot be read.</summary>
    int PageCount(byte[] pdf);

    /// <summary>One page as a 1280x720 PNG, letterboxed on black so the aspect ratio is kept.</summary>
    byte[] RenderPng(byte[] pdf, int pageIndex, CancellationToken ct);
}
