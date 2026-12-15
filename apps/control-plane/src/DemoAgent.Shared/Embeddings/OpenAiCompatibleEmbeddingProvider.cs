using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace DemoAgent.Shared.Embeddings;

/// <summary>
/// <c>POST {base}/v1/embeddings</c> as served by OpenAI and by Ollama's OpenAI-compatible API. Texts are sent in
/// batches of <see cref="BatchSize"/>; every vector must have <see cref="Dimensions"/> entries. Errors name the status
/// only, never the key or the texts.
/// </summary>
public sealed class OpenAiCompatibleEmbeddingProvider : IEmbeddingProvider
{
    public const int BatchSize = 16;
    private readonly HttpClient _http;
    private readonly string _apiModel;
    private readonly string? _apiKey;

    public OpenAiCompatibleEmbeddingProvider(HttpClient http, string model, string apiModel, int dimensions, string? apiKey)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiModel);
        _http = http;
        Model = model;
        _apiModel = apiModel;
        Dimensions = dimensions;
        _apiKey = apiKey;
    }

    public string Model { get; }

    public int Dimensions { get; }

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var vectors = new List<float[]>(texts.Count);
        foreach (var batch in texts.Chunk(BatchSize))
        {
            vectors.AddRange(await EmbedBatchAsync(batch, ct).ConfigureAwait(false));
        }

        return vectors;
    }

    private async Task<IEnumerable<float[]>> EmbedBatchAsync(string[] batch, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/embeddings")
        {
            Content = JsonContent.Create(new EmbeddingRequest(_apiModel, batch)),
        };
        if (!string.IsNullOrEmpty(_apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new EmbeddingException($"The embedding service answered {(int)response.StatusCode}.");
        }

        var body = await response.Content.ReadFromJsonAsync<EmbeddingResponse>(ct).ConfigureAwait(false);
        var data = body?.Data;
        if (data is null || data.Count != batch.Length)
        {
            throw new EmbeddingException("The embedding service returned the wrong number of vectors.");
        }

        var ordered = data.OrderBy(d => d.Index).Select(d => d.Embedding).ToList();
        if (ordered.Any(v => v is null || v.Length != Dimensions))
        {
            throw new EmbeddingException($"The embedding service returned vectors that are not {Dimensions}-dimensional (check EMBEDDING_DIM).");
        }

        return ordered!;
    }

    private sealed record EmbeddingRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] string[] Input);

    private sealed record EmbeddingResponse([property: JsonPropertyName("data")] List<EmbeddingItem>? Data);

    private sealed record EmbeddingItem(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("embedding")] float[]? Embedding);
}
