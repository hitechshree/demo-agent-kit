namespace DemoAgent.Core.Api.Decks;

/// <summary>A slide deck as admins see it (ADR 0032).</summary>
internal sealed record DeckResponse(
    Guid Id, Guid? AppId, string Title, string SourceType, string Status, int SlideCount, string? LastError,
    DateTimeOffset CreatedAt, DateTimeOffset? RenderedAt);

/// <summary>One rendered slide. <c>ImageUrl</c> is a signed same-origin URL valid for 3 h; text and notes are untrusted.</summary>
internal sealed record SlideResponse(int SlideIndex, string? Title, string Text, string Notes, string ImageUrl);

internal sealed record DeckDetailResponse(DeckResponse Deck, IReadOnlyList<SlideResponse> Slides);

/// <summary>A ready deck a worker may present (GET /internal/v1/worker/decks).</summary>
internal sealed record WorkerDeckSummary(Guid Id, string Title, int SlideCount);

internal sealed record WorkerDeckList(IReadOnlyList<WorkerDeckSummary> Decks);

internal sealed record WorkerDeck(Guid Id, string Title, int SlideCount, IReadOnlyList<SlideResponse> Slides);
