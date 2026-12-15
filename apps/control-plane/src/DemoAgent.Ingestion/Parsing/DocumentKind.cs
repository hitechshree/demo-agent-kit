namespace DemoAgent.Ingestion.Parsing;

/// <summary>The formats the ingestion service reads (03-api.md 4.3: pdf, docx, pptx, md, txt; plus HTML pages).</summary>
public enum DocumentKind
{
    Unknown,
    Html,
    Pdf,
    Docx,
    Pptx,
    Markdown,
    Text,
}
