using System.Text;
using DemoAgent.Ingestion.Documents;

namespace DemoAgent.Ingestion.Parsing;

/// <summary>Parses bytes of a known <see cref="DocumentKind"/>. Library exceptions surface as <see cref="IngestionException"/>.</summary>
internal static class DocumentParser
{
    public static ParsedDocument Parse(DocumentKind format, byte[] bytes, Uri uri, string? title, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentNullException.ThrowIfNull(uri);
        try
        {
            return format switch
            {
                DocumentKind.Html => HtmlDocumentParser.Parse(Decode(bytes), uri).Document,
                DocumentKind.Markdown => MarkdownDocumentParser.Parse(Decode(bytes), uri.OriginalString, title),
                DocumentKind.Text => TextDocumentParser.Parse(Decode(bytes), uri.OriginalString, title),
                DocumentKind.Pdf => PdfDocumentParser.Parse(bytes, uri.OriginalString, title, ct),
                DocumentKind.Docx => WordDocumentParser.Parse(Checked(bytes), uri.OriginalString, title, ct),
                DocumentKind.Pptx => SlideDocumentParser.Parse(Checked(bytes), uri.OriginalString, title, ct),
                _ => throw new IngestionException("Unsupported document type."),
            };
        }
        catch (Exception ex) when (ex is not (IngestionException or OperationCanceledException or OutOfMemoryException))
        {
            throw new IngestionException($"The {format.ToString().ToLowerInvariant()} document could not be read.", ex);
        }
    }

    private static MemoryStream Checked(byte[] bytes)
    {
        OpenXmlLimits.CheckPackage(bytes);
        return new MemoryStream(bytes, writable: false);
    }

    /// <summary>UTF-8 (BOM-aware, invalid bytes replaced); pages that declare other charsets are rare enough to accept the loss.</summary>
    public static string Decode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
