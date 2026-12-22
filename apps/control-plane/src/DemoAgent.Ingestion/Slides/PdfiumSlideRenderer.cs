using PDFtoImage;
using SkiaSharp;

namespace DemoAgent.Ingestion.Slides;

/// <summary>
/// PDF pages to 1280x720 PNG with PDFium (PDFtoImage 6.0.0, MIT; PDFium and SkiaSharp native binaries for Windows,
/// Linux and macOS ship in the NuGet packages, no system install; ADR 0032). Each page is rendered at the largest size
/// that fits the frame with its aspect ratio kept, on white, then centred on a black 1280x720 canvas.
/// </summary>
// PDFtoImage marks its API Windows/Linux/macOS (plus mobile/browser); the Ingestion service runs only on Linux (container)
// and Windows/macOS (development), so the platform check is suppressed for this adapter alone.
#pragma warning disable CA1416
internal sealed class PdfiumSlideRenderer : ISlideRenderer
{
    public int PageCount(byte[] pdf)
    {
        try
        {
            return Conversion.GetPageCount(pdf, password: null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new IngestionException("The PDF could not be read; it may be damaged or password protected.", ex);
        }
    }

    public byte[] RenderPng(byte[] pdf, int pageIndex, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var size = Conversion.GetPageSize(pdf, pageIndex, password: null);
            var (width, height, left, top) = SlideSize.Fit(size.Width, size.Height);
            var options = new RenderOptions { Width = width, Height = height, WithAspectRatio = false, BackgroundColor = SKColors.White };
            using var page = Conversion.ToImage(pdf, pageIndex, password: null, options);
            using var frame = new SKBitmap(SlideSize.Width, SlideSize.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
            using (var canvas = new SKCanvas(frame))
            {
                canvas.Clear(SKColors.Black);
                using var pageImage = SKImage.FromBitmap(page);
                canvas.DrawImage(pageImage, SKRect.Create(left, top, width, height), new SKSamplingOptions(SKFilterMode.Linear));
            }

            using var image = SKImage.FromBitmap(frame);
            using var png = image.Encode(SKEncodedImageFormat.Png, 100);
            return png.ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            throw new IngestionException($"Slide {pageIndex + 1} could not be rendered.", ex);
        }
    }
}
#pragma warning restore CA1416
