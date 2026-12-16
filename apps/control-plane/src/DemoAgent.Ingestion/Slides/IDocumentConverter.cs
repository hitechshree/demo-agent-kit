namespace DemoAgent.Ingestion.Slides;

/// <summary>Converts an office presentation to PDF (LibreOffice headless in production, a fake in tests; ADR 0032).</summary>
public interface IDocumentConverter
{
    /// <summary>The PDF bytes; throws <see cref="IngestionException"/> with a safe message on failure.</summary>
    Task<byte[]> ConvertToPdfAsync(byte[] presentation, string extension, CancellationToken ct);
}
