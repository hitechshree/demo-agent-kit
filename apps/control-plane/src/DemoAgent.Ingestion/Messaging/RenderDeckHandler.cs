using DemoAgent.Ingestion.Slides;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;

namespace DemoAgent.Ingestion.Messaging;

/// <summary>
/// Consumes <c>slides.render</c> (ADR 0032). The tenant comes from the message, which only Core.Api sends with the
/// tenant of the admin's validated JWT (hard rule 7). Idempotent: a rendered deck is not claimed again.
/// </summary>
internal sealed class RenderDeckHandler(DeckRenderJob job) : IMessageHandler<RenderDeck>
{
    public Task HandleAsync(RenderDeck message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TenantId == Guid.Empty || message.DeckId == Guid.Empty)
        {
            throw new InvalidOperationException("The render message names no tenant or deck.");
        }

        return job.RunAsync(message.TenantId, message.DeckId, ct);
    }
}
