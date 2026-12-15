namespace DemoAgent.Ingestion.Documents;

/// <summary>A page or file reduced to headed sections of plain text. Its content is untrusted (hard rule 5).</summary>
internal sealed record ParsedDocument(string Uri, string? Title, IReadOnlyList<DocumentSection> Sections);
