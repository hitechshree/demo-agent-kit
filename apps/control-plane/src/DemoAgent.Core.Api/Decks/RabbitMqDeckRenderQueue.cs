using DemoAgent.Core.Api.Api;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Messaging;

namespace DemoAgent.Core.Api.Decks;

/// <summary>
/// Sends <see cref="RenderDeck"/> to the Ingestion service (queue <c>slides.render</c>, ADR 0032). The tenant is the
/// caller's, from the validated JWT (hard rule 7). A broker that is down or a missing queue is a 503 so the endpoint
/// can roll its state back.
/// </summary>
internal sealed class RabbitMqDeckRenderQueue(IMessagePublisher publisher, TimeProvider clock) : IDeckRenderQueue
{
    public async Task EnqueueRenderAsync(Guid tenantId, Guid deckId, CancellationToken ct)
    {
        var message = new RenderDeck(correlationId: deckId, deckId: deckId, messageId: Guid.CreateVersion7(), schemaVersion: 1,
            sentAt: clock.GetUtcNow(), tenantId: tenantId);
        bool routed;
        try
        {
            routed = await publisher.PublishAsync(string.Empty, KnowledgeQueues.RenderDeck, message, mandatory: true,
                expiration: null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw UnavailableDeckRenderQueue.Unavailable();
        }

        if (!routed)
        {
            throw UnavailableDeckRenderQueue.Unavailable();
        }
    }
}
