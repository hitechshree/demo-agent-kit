using Microsoft.Extensions.Configuration;

namespace DemoAgent.Shared.Embeddings;

/// <summary>Embedding settings from the environment (docs/build/07-infra-config.md).</summary>
public sealed class EmbeddingOptions
{
    /// <summary><c>provider/model-id</c>: <c>ollama/bge-m3</c>, <c>openai/text-embedding-3-small</c> or <c>fake/hash</c>.</summary>
    [ConfigurationKeyName("EMBEDDING_MODEL")]
    public string Model { get; set; } = string.Empty;

    /// <summary>Native vector length of the model; at most <see cref="EmbeddingVectors.StoredDimensions"/>.</summary>
    [ConfigurationKeyName("EMBEDDING_DIM")]
    public int Dimensions { get; set; } = 1024;

    [ConfigurationKeyName("OLLAMA_BASE_URL")]
    public string OllamaBaseUrl { get; set; } = "http://127.0.0.1:11434";

    [ConfigurationKeyName("OPENAI_API_KEY")]
    public string? OpenAiApiKey { get; set; }
}
