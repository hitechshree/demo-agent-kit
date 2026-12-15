using DemoAgent.Shared.Embeddings;

namespace DemoAgent.UnitTests.Ingestion;

/// <summary>
/// Smoke test against a real local model (Ollama, keyless). Runs only with LIVE_TESTS=1 (hard rule 11); model and URL
/// from EMBEDDING_MODEL / EMBEDDING_DIM / OLLAMA_BASE_URL, defaulting to ollama/bge-m3 at 127.0.0.1:11434.
/// </summary>
[Trait("Category", "Live")]
public sealed class LiveEmbeddingTests
{
    [Fact]
    public async Task Ollama_embeddings_have_the_configured_size_and_rank_by_meaning()
    {
        if (Environment.GetEnvironmentVariable("LIVE_TESTS") != "1")
        {
            return;
        }

        var model = Environment.GetEnvironmentVariable("EMBEDDING_MODEL") is { Length: > 0 } m ? m : "ollama/bge-m3";
        var dims = int.TryParse(Environment.GetEnvironmentVariable("EMBEDDING_DIM"), out var d) ? d : 1024;
        var baseUrl = Environment.GetEnvironmentVariable("OLLAMA_BASE_URL") is { Length: > 0 } u ? u : "http://127.0.0.1:11434";
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromMinutes(3) };
        var provider = new OpenAiCompatibleEmbeddingProvider(http, model, model[(model.IndexOf('/', StringComparison.Ordinal) + 1)..], dims, null);

        var vectors = await provider.EmbedAsync(
            ["How much does the enterprise plan cost?", "The Enterprise plan is priced per contract.", "Reports export to CSV.",
                "एंटरप्राइज़ योजना की कीमत कितनी है?"], default);

        Assert.All(vectors, v => Assert.Equal(dims, v.Length));
        Assert.True(Cosine(vectors[0], vectors[1]) > Cosine(vectors[0], vectors[2]));
        Assert.True(Cosine(vectors[3], vectors[1]) > Cosine(vectors[3], vectors[2]));
    }

    private static double Cosine(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }
}
