namespace DemoAgent.Ingestion.Chunking;

/// <summary>A chunk ready to embed and store. <see cref="ContentHash"/> is sha256(text), the per-source dedupe key.</summary>
internal sealed record ChunkText(
    string DocUri, string? DocTitle, IReadOnlyList<string> HeadingPath, string Text, int TokenCount, string? Language,
    string ContentHash)
{
    /// <summary>What is embedded: title and heading path give a short passage its context.</summary>
    public string EmbeddingInput()
    {
        var context = string.Join(" > ", new[] { DocTitle }.Concat(HeadingPath).Where(s => !string.IsNullOrWhiteSpace(s)));
        return context.Length == 0 ? Text : context + "\n" + Text;
    }
}
