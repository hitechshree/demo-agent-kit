namespace DemoAgent.Ingestion.Slides;

/// <summary>Text of one slide: its title (if any), body text and speaker notes. Untrusted document text (hard rule 5).</summary>
public sealed record SlideText(string? Title, string Text, string Notes)
{
    public static readonly SlideText Empty = new(null, string.Empty, string.Empty);
}
