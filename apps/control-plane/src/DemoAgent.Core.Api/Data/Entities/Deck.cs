namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>An uploaded slide deck (PDF or PPTX) rendered to 1280x720 PNG slides for meetings (knowledge.decks, ADR 0032).</summary>
public sealed class Deck
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public Guid? AppId { get; init; }
    public required string Title { get; init; }
    public required string SourceKey { get; init; }
    public required string SourceType { get; init; }
    public string Status { get; init; } = "pending";
    public int SlideCount { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? RenderedAt { get; init; }
}
