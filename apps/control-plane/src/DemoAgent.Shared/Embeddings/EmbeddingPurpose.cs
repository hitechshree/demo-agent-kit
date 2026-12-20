namespace DemoAgent.Shared.Embeddings;

/// <summary>
/// What a text is embedded for. Models trained with task prefixes (Sarvam's EmbeddingGemma 2) embed search queries and
/// indexed passages differently; other providers ignore it (ADR 0037).
/// </summary>
public enum EmbeddingPurpose
{
    Document,
    Query,
}
