namespace DemoAgent.Ingestion.Slides;

/// <summary>Slide image size: the stage page is a fixed 1280x720 frame (06-frontend.md section 2).</summary>
public static class SlideSize
{
    public const int Width = 1280;
    public const int Height = 720;

    /// <summary>The largest size with the page's aspect ratio that fits the frame, and its offset (centred).</summary>
    public static (int Width, int Height, int Left, int Top) Fit(double pageWidth, double pageHeight)
    {
        if (pageWidth <= 0 || pageHeight <= 0 || double.IsNaN(pageWidth) || double.IsNaN(pageHeight))
        {
            return (Width, Height, 0, 0);
        }

        var scale = Math.Min(Width / pageWidth, Height / pageHeight);
        var w = Math.Clamp((int)Math.Round(pageWidth * scale), 1, Width);
        var h = Math.Clamp((int)Math.Round(pageHeight * scale), 1, Height);
        return (w, h, (Width - w) / 2, (Height - h) / 2);
    }
}
