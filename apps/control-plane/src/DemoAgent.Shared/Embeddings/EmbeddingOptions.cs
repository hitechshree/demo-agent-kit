using DemoAgent.Shared.Sarvam;
using Microsoft.Extensions.Configuration;

namespace DemoAgent.Shared.Embeddings;

/// <summary>Embedding settings from the environment (docs/build/07-infra-config.md).</summary>
public sealed class EmbeddingOptions
{
    /// <summary>
    /// <c>provider/model-id</c>: <c>ollama/bge-m3</c>, <c>openai/text-embedding-3-small</c>,
    /// <c>sarvam/embeddinggemma-2</c> or <c>fake/hash</c>.
    /// </summary>
    [ConfigurationKeyName("EMBEDDING_MODEL")]
    public string Model { get; set; } = string.Empty;

    /// <summary>Native vector length of the model; at most <see cref="EmbeddingVectors.StoredDimensions"/>.</summary>
    [ConfigurationKeyName("EMBEDDING_DIM")]
    public int Dimensions { get; set; } = 1024;

    [ConfigurationKeyName("OLLAMA_BASE_URL")]
    public string OllamaBaseUrl { get; set; } = "http://127.0.0.1:11434";

    [ConfigurationKeyName("OPENAI_API_KEY")]
    public string? OpenAiApiKey { get; set; }

    /// <summary>Sarvam AI key (ADR 0037); read from the environment only, never logged.</summary>
    [ConfigurationKeyName("SARVAM_API_KEY")]
    public string? SarvamApiKey { get; set; }

    [ConfigurationKeyName("SARVAM_BASE_URL")]
    public string SarvamBaseUrl { get; set; } = SarvamApi.DefaultBaseUrl;

    /// <summary>Retries of a transient Sarvam failure (Polly, exponential backoff); 0 disables them.</summary>
    [ConfigurationKeyName("SARVAM_MAX_RETRIES")]
    public int SarvamMaxRetries { get; set; } = 3;
}
