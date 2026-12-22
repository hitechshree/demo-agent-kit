using DemoAgent.Core.Api.Api;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Messaging;

namespace DemoAgent.Core.Api.Services;

/// <summary>
/// Sends <see cref="IngestKnowledgeSource"/> to the Ingestion service (queue <c>knowledge.ingest</c>, ADR 0017). The
/// tenant is the caller's, from the validated JWT (hard rule 7). A broker that is down or a missing queue is a 503 so
/// the endpoint can roll its state back.
/// </summary>
internal sealed class RabbitMqIngestionQueue(IMessagePublisher publisher, TimeProvider clock) : IIngestionQueue
{
    public async Task EnqueueAsync(Guid tenantId, Guid sourceId, CancellationToken ct)
    {
        var message = new IngestKnowledgeSource(correlationId: sourceId, messageId: Guid.CreateVersion7(), schemaVersion: 1,
            sentAt: clock.GetUtcNow(), sourceId: sourceId, tenantId: tenantId);
        bool routed;
        try
        {
            routed = await publisher.PublishAsync(string.Empty, KnowledgeQueues.Ingest, message, mandatory: true, expiration: null, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Unavailable();
        }

        if (!routed)
        {
            throw Unavailable();
        }
    }

    private static ApiException Unavailable() =>
        new(ErrorCodes.NoCapacity, StatusCodes.Status503ServiceUnavailable, "Service unavailable",
            "Knowledge ingestion is not reachable right now; try again shortly.");
}
