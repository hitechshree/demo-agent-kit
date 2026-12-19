using DemoAgent.Ingestion.Documents;

namespace DemoAgent.Ingestion.Crawling;

/// <summary>Documents read from a source, with how many items failed and the first failure's safe message.</summary>
internal sealed record CrawlResult(IReadOnlyList<ParsedDocument> Documents, int Failed, string? FirstError);
