using DemoAgent.Ingestion.Jobs;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;

namespace DemoAgent.Ingestion.Messaging;

/// <summary>
/// Consumes <c>knowledge.ingest</c>. The tenant comes from the message, which only Core.Api sends with the tenant of
/// the admin's validated JWT (hard rule 7). Idempotent: a finished source is not claimed again.
/// </summary>
internal sealed class IngestKnowledgeSourceHandler(IngestionJob job) : IMessageHandler<IngestKnowledgeSource>
{
    public Task HandleAsync(IngestKnowledgeSource message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.TenantId == Guid.Empty || message.SourceId == Guid.Empty)
        {
            throw new InvalidOperationException("The ingest message names no tenant or source.");
        }

        return job.RunAsync(message.TenantId, message.SourceId, ct);
    }
}
