namespace DemoAgent.Core.Api.Decks;

/// <summary>Queues a deck for rendering by the Ingestion service (queue <c>slides.render</c>, ADR 0032).</summary>
internal interface IDeckRenderQueue
{
    Task EnqueueRenderAsync(Guid tenantId, Guid deckId, CancellationToken ct);
}
