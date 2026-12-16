namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>A website, sitemap or file the agent may quote from (knowledge.sources).</summary>
public sealed class KnowledgeSource
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public Guid? AppId { get; init; }
    public required string Type { get; init; }
    public required string Uri { get; init; }
    public string? Title { get; init; }
    public string[] IncludeGlobs { get; init; } = [];
    public string[] ExcludeGlobs { get; init; } = [];
    public int MaxPages { get; init; } = 300;
    public string Status { get; init; } = "pending";
    public DateTimeOffset? LastIngestedAt { get; init; }
    public string? LastError { get; init; }
    public int ChunkCount { get; init; }

    /// <summary>When the current ingestion run claimed the source; null unless <c>ingesting</c> (ADR 0040).</summary>
    public DateTimeOffset? IngestingSince { get; init; }

    /// <summary>Times the sweeper reset this source after a stuck run, since the last success or manual ingest.</summary>
    public int IngestRetries { get; init; }
}
