using DemoAgent.Ingestion.Documents;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>
/// Turns an uploaded file into sections for the chunker. <see cref="LocalDocumentParser"/> reads it in process;
/// <see cref="RoutingDocumentParser"/> sends scans, images and non-Latin PDFs to Sarvam (DOC_PARSER_PROVIDER=sarvam,
/// ADR 0037). Throws <see cref="IngestionException"/> with a safe message when nothing can be read.
/// </summary>
internal interface IDocumentParser
{
    Task<ParsedDocument> ParseAsync(DocumentInput input, CancellationToken ct);
}
