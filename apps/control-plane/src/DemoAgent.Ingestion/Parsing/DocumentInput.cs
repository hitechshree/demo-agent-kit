namespace DemoAgent.Ingestion.Parsing;

/// <summary>An uploaded file to parse: its tenant (for the page cap), kind, bytes, object key and title.</summary>
internal sealed record DocumentInput(Guid TenantId, DocumentKind Kind, byte[] Bytes, string Uri, string? Title)
{
    public string FileName => Path.GetFileName(Uri);
}
