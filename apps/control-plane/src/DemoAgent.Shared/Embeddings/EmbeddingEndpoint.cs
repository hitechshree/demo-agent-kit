namespace DemoAgent.Shared.Embeddings;

/// <summary>
/// Path of an OpenAI-shaped embeddings endpoint relative to the client's base address, and how the key is sent:
/// <c>Authorization: Bearer</c> when <paramref name="KeyHeader"/> is null, else that header (Sarvam:
/// <c>api-subscription-key</c>). No key means no auth header (Ollama).
/// </summary>
public sealed record EmbeddingEndpoint(string Path, string? ApiKey, string? KeyHeader)
{
    /// <summary>The key never appears in logs or exception messages through this record.</summary>
    public override string ToString() => $"EmbeddingEndpoint {{ Path = {Path} }}";
}
