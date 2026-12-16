namespace DemoAgent.Shared.Messaging;

/// <summary>Queues of the knowledge pipeline (infra/rabbitmq/definitions.json, ADR 0017).</summary>
public static class KnowledgeQueues
{
    /// <summary>
    /// <see cref="Contracts.IngestKnowledgeSource"/> from Core.Api to the Ingestion service, published on the default
    /// exchange with this routing key; dead-letters to <c>demo.dead</c>.
    /// </summary>
    public const string Ingest = "knowledge.ingest";

    /// <summary>
    /// <see cref="Contracts.RenderDeck"/> from Core.Api to the Ingestion service (slide decks, ADR 0032), default
    /// exchange, dead-letters to <c>demo.dead</c>.
    /// </summary>
    public const string RenderDeck = "slides.render";
}
