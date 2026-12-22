namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>
/// One rendered slide (knowledge.deck_slides, ADR 0032): the PNG's object-store key, the slide text and the speaker notes.
/// Text and notes are untrusted document text (hard rule 5).
/// </summary>
public sealed class DeckSlide
{
    public required Guid TenantId { get; init; }
    public required Guid DeckId { get; init; }
    public required int SlideIndex { get; init; }
    public required string ImageKey { get; init; }
    public string? Title { get; init; }
    public string Text { get; init; } = string.Empty;
    public string Notes { get; init; } = string.Empty;
}
