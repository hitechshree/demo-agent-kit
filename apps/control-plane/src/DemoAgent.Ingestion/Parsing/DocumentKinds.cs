namespace DemoAgent.Ingestion.Parsing;

/// <summary>Maps file extensions and HTTP media types to <see cref="DocumentKind"/>.</summary>
internal static class DocumentKinds
{
    public static DocumentKind FromExtension(string pathOrKey)
    {
        ArgumentNullException.ThrowIfNull(pathOrKey);
        return Path.GetExtension(pathOrKey).ToLowerInvariant() switch
        {
            ".pdf" => DocumentKind.Pdf,
            ".docx" => DocumentKind.Docx,
            ".pptx" => DocumentKind.Pptx,
            ".md" or ".markdown" => DocumentKind.Markdown,
            ".txt" => DocumentKind.Text,
            ".html" or ".htm" => DocumentKind.Html,
            ".png" or ".jpg" or ".jpeg" or ".tif" or ".tiff" => DocumentKind.Image,
            _ => DocumentKind.Unknown,
        };
    }

    public static DocumentKind FromMediaType(string? mediaType) => (mediaType ?? string.Empty).ToLowerInvariant() switch
    {
        "text/html" or "application/xhtml+xml" => DocumentKind.Html,
        "application/pdf" => DocumentKind.Pdf,
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => DocumentKind.Docx,
        "application/vnd.openxmlformats-officedocument.presentationml.presentation" => DocumentKind.Pptx,
        "text/markdown" => DocumentKind.Markdown,
        "text/plain" => DocumentKind.Text,
        _ => DocumentKind.Unknown,
    };

    /// <summary>The media type sent with a file to a document service.</summary>
    public static string MediaTypeOf(string fileName) => Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".tif" or ".tiff" => "image/tiff",
        _ => "application/octet-stream",
    };
}
