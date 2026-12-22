using DemoAgent.Shared.Http;
using DemoAgent.Shared.Sarvam;

namespace DemoAgent.Shared.Embeddings;

/// <summary>
/// Sarvam AI's EmbeddingGemma 2 (<c>sarvam/embeddinggemma-2</c>, ADR 0037): OpenAI-compatible
/// <c>POST /v2/embeddings</c>, 768-dimension unit vectors, stored zero-padded to 1536 like every model (ADR 0017).
/// The model is trained with task prefixes the API does not add, so queries get <see cref="QueryPrefix"/> and indexed
/// passages <see cref="DocumentPrefix"/>. Inputs are capped at <see cref="MaxInputChars"/> (8,192 estimated tokens;
/// chunks are ~500 tokens, so only a pathological text is cut). Switching EMBEDDING_MODEL to or from this model
/// requires re-ingesting every knowledge source.
/// </summary>
public sealed class SarvamEmbeddingProvider : IEmbeddingProvider
{
    public const string Path = "v2/embeddings";
    public const int NativeDimensions = 768;
    public const string QueryPrefix = "task: search result | query: ";
    public const string DocumentPrefix = "title: none | text: ";
    public const int MaxInputChars = 20_000;
    private readonly OpenAiCompatibleEmbeddingProvider _inner;

    public SarvamEmbeddingProvider(HttpClient http, string apiModel, int dimensions, string apiKey, int maxRetries,
        TimeSpan? retryBaseDelay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _inner = new OpenAiCompatibleEmbeddingProvider(http, "sarvam/" + apiModel, apiModel, dimensions,
            new EmbeddingEndpoint(Path, apiKey, SarvamApi.KeyHeader), TransientHttpRetry.Create(maxRetries, retryBaseDelay));
    }

    public string Model => _inner.Model;

    public int Dimensions => _inner.Dimensions;

    /// <summary>Without a purpose the texts are treated as indexed passages.</summary>
    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        EmbedAsync(texts, EmbeddingPurpose.Document, ct);

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPurpose purpose, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var prefix = purpose == EmbeddingPurpose.Query ? QueryPrefix : DocumentPrefix;
        return _inner.EmbedAsync([.. texts.Select(t => prefix + (t.Length > MaxInputChars ? t[..MaxInputChars] : t))], ct);
    }
}
