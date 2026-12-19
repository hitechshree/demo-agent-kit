namespace DemoAgent.Ingestion.Data;

/// <summary>Deck rows for the render job (ADR 0032). Every call runs under the given tenant (RLS).</summary>
public interface IDeckStore
{
    /// <summary>Marks a pending (or interrupted) deck <c>rendering</c>; null when it is gone or already done.</summary>
    Task<DeckRecord?> ClaimAsync(Guid tenantId, Guid deckId, CancellationToken ct);

    /// <summary>
    /// Replaces the deck's slides and marks it <c>ready</c>. Returns the previous slide count (so surplus images can be
    /// deleted), or null when the deck was deleted meanwhile.
    /// </summary>
    Task<int?> ReplaceSlidesAsync(Guid tenantId, Guid deckId, IReadOnlyList<NewSlide> slides, CancellationToken ct);

    Task FailAsync(Guid tenantId, Guid deckId, string error, CancellationToken ct);
}
