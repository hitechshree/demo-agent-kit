using Pgvector;

namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>An embedded passage of a knowledge source (knowledge.chunks).</summary>
public sealed class KnowledgeChunk
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }
    public required Guid SourceId { get; init; }
    public required string DocUri { get; init; }
    public string? DocTitle { get; init; }
    public string[]? HeadingPath { get; init; }
    public required string Text { get; init; }
    public required int TokenCount { get; init; }
    public string? Language { get; init; }
    public required Vector Embedding { get; init; }
    public required string ContentHash { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
