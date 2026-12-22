namespace DemoAgent.Ingestion.Data;

/// <summary>A claimed deck: where its upload is and whether it is a PDF or a PPTX (ADR 0032).</summary>
public sealed record DeckRecord(Guid Id, Guid TenantId, string SourceKey, string SourceType);
