namespace DemoAgent.Ingestion.Sweeping;

/// <summary>Puts a source back on <c>knowledge.ingest</c> (ADR 0047).</summary>
internal interface IIngestRequeue
{
    /// <summary>True when the broker confirmed and routed the message.</summary>
    Task<bool> EnqueueAsync(Guid tenantId, Guid sourceId, CancellationToken ct);
}
