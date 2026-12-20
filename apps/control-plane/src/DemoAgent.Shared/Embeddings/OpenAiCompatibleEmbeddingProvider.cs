using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using DemoAgent.Shared.Http;
using Polly;

namespace DemoAgent.Shared.Embeddings;

/// <summary>
/// <c>POST {base}/{path}</c> in the OpenAI embeddings shape, as served by OpenAI, by Ollama's OpenAI-compatible API
/// (<c>v1/embeddings</c>) and by Sarvam (<c>v2/embeddings</c>, ADR 0037). Texts are sent in batches of
/// <see cref="BatchSize"/>; every vector must have <see cref="Dimensions"/> entries. Transient failures are retried
/// (Polly, <see cref="TransientHttpRetry"/>); 402 is not. Errors name the status only, never the key or the texts.
/// </summary>
public sealed class OpenAiCompatibleEmbeddingProvider : IEmbeddingProvider
{
    public const int BatchSize = 16;
    public const string DefaultPath = "v1/embeddings";
    private readonly HttpClient _http;
    private readonly string _apiModel;
    private readonly EmbeddingEndpoint _endpoint;
    private readonly ResiliencePipeline<HttpResponseMessage> _retry;

    public OpenAiCompatibleEmbeddingProvider(HttpClient http, string model, string apiModel, int dimensions, string? apiKey)
        : this(http, model, apiModel, dimensions, new EmbeddingEndpoint(DefaultPath, apiKey, null), ResiliencePipeline<HttpResponseMessage>.Empty)
    {
    }

    public OpenAiCompatibleEmbeddingProvider(HttpClient http, string model, string apiModel, int dimensions,
        EmbeddingEndpoint endpoint, ResiliencePipeline<HttpResponseMessage> retry)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiModel);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(retry);
        _http = http;
        Model = model;
        _apiModel = apiModel;
        Dimensions = dimensions;
        _endpoint = endpoint;
        _retry = retry;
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
        HttpResponseMessage response;
        try
        {
            response = await _retry.ExecuteAsync(async token =>
            {
                using var request = CreateRequest(batch);
                return await _http.SendAsync(request, token).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new EmbeddingException($"The embedding service could not be reached ({ex.GetType().Name}).", ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                throw new EmbeddingException("The embedding service answered 402: the account has no credits left.");
            }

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
    }

    private HttpRequestMessage CreateRequest(string[] batch)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _endpoint.Path)
        {
            Content = JsonContent.Create(new EmbeddingRequest(_apiModel, batch)),
        };
        if (string.IsNullOrEmpty(_endpoint.ApiKey))
        {
            return request;
        }

        if (_endpoint.KeyHeader is { Length: > 0 } header)
        {
            request.Headers.TryAddWithoutValidation(header, _endpoint.ApiKey);
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _endpoint.ApiKey);
        }

        return request;
    }

    private sealed record EmbeddingRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] string[] Input);

    private sealed record EmbeddingResponse([property: JsonPropertyName("data")] List<EmbeddingItem>? Data);

    private sealed record EmbeddingItem(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("embedding")] float[]? Embedding);
}
