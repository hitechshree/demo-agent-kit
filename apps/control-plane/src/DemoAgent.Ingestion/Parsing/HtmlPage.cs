using DemoAgent.Ingestion.Documents;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>A parsed HTML page and the absolute http(s) links it contains (fragments removed).</summary>
internal sealed record HtmlPage(ParsedDocument Document, IReadOnlyList<Uri> Links);
