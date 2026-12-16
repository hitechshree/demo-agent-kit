namespace DemoAgent.Ingestion.Parsing;

/// <summary>
/// The formats the ingestion service reads (03-api.md 4.3: pdf, docx, pptx, md, txt; plus HTML pages). Images (png, jpg,
/// tiff) are read only by the Sarvam document parser (ADR 0037).
/// </summary>
public enum DocumentKind
{
    Unknown,
    Html,
    Pdf,
    Docx,
    Pptx,
    Markdown,
    Text,
    Image,
}
