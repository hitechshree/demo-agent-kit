namespace DemoAgent.Shared.Embeddings;

/// <summary>
/// Turns text into vectors for knowledge search (ADR 0017). Ingestion and Core.Api must use the same model: vectors of
/// different models are not comparable, so changing EMBEDDING_MODEL means re-ingesting every source.
/// </summary>
public interface IEmbeddingProvider
{
    /// <summary>The configured model, <c>provider/model-id</c>.</summary>
    string Model { get; }

    /// <summary>Length of every vector this provider returns (EMBEDDING_DIM).</summary>
    int Dimensions { get; }

    /// <summary>One vector per input text, in input order.</summary>
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct);

    /// <summary>
    /// One vector per input text, embedded for <paramref name="purpose"/> (search query or indexed passage). Providers
    /// without task prefixes embed both the same way (ADR 0037).
    /// </summary>
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, EmbeddingPurpose purpose, CancellationToken ct) =>
        EmbedAsync(texts, ct);
}
