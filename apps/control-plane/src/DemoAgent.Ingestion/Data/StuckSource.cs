namespace DemoAgent.Ingestion.Data;

/// <summary>A knowledge source stuck in <c>ingesting</c>, found across tenants by the sweeper (ADR 0047).</summary>
internal readonly record struct StuckSource(Guid TenantId, Guid SourceId);
