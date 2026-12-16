using DemoAgent.Core.Api.Api;
using DemoAgent.Shared.Http;

namespace DemoAgent.Core.Api.Decks;

/// <summary>Without RABBITMQ_URL (local/dev/test only) deck rendering answers 503 and the upload is rolled back.</summary>
internal sealed class UnavailableDeckRenderQueue : IDeckRenderQueue
{
    public Task EnqueueRenderAsync(Guid tenantId, Guid deckId, CancellationToken ct) => throw Unavailable();

    public static ApiException Unavailable() =>
        new(ErrorCodes.NoCapacity, StatusCodes.Status503ServiceUnavailable, "Service unavailable",
            "Slide rendering is not reachable right now; try again shortly.");
}
