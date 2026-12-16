namespace DemoAgent.Ingestion.Slides;

/// <summary>Limits for deck rendering (ADR 0032).</summary>
public sealed record SlideLimits
{
    public int MaxSlides { get; init; } = 200;
    public long MaxPdfBytes { get; init; } = 100L * 1024 * 1024;
    public int MaxTextChars { get; init; } = 20_000;
    public int MaxTitleChars { get; init; } = 300;
    public TimeSpan ConversionTimeout { get; init; } = TimeSpan.FromMinutes(3);
    public TimeSpan JobTimeout { get; init; } = TimeSpan.FromMinutes(20);
}
