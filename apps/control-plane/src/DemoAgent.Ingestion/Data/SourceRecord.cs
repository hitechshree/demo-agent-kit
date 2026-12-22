namespace DemoAgent.Ingestion.Data;

/// <summary>The knowledge source being ingested (knowledge.sources).</summary>
internal sealed record SourceRecord(
    Guid Id, Guid TenantId, string Type, string Uri, string? Title, IReadOnlyList<string> IncludeGlobs,
    IReadOnlyList<string> ExcludeGlobs, int MaxPages);
