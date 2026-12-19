using DemoAgent.Ingestion.Documents;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>The in-process parsers (ADR 0017), run off the consumer thread. Images need the Sarvam parser.</summary>
internal sealed class LocalDocumentParser : IDocumentParser
{
    public Task<ParsedDocument> ParseAsync(DocumentInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Kind == DocumentKind.Image)
        {
            throw new IngestionException("Images can only be read with DOC_PARSER_PROVIDER=sarvam.");
        }

        // Synchronous parsers; cancellation is checked between pages and paragraphs.
        return Task.Run(() => DocumentParser.Parse(input.Kind, input.Bytes, new Uri(input.Uri, UriKind.Relative), input.Title, ct), ct);
    }
}
