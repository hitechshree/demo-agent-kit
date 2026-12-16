using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;

namespace DemoAgent.Ingestion.Sweeping;

/// <summary>
/// Publishes <see cref="IngestKnowledgeSource"/> on the default exchange to <c>knowledge.ingest</c>, mandatory with
/// confirms, exactly as Core.Api does (ADR 0017). The tenant is the source row's own tenant.
/// </summary>
internal sealed class RabbitMqIngestRequeue(IMessagePublisher publisher, TimeProvider clock) : IIngestRequeue
{
    public Task<bool> EnqueueAsync(Guid tenantId, Guid sourceId, CancellationToken ct)
    {
        var message = new IngestKnowledgeSource(correlationId: sourceId, messageId: Guid.CreateVersion7(), schemaVersion: 1,
            sentAt: clock.GetUtcNow(), sourceId: sourceId, tenantId: tenantId);
        return publisher.PublishAsync(string.Empty, KnowledgeQueues.Ingest, message, mandatory: true, expiration: null, ct);
    }
}
