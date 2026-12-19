using System.Net;
using System.Text;
using System.Text.Json;
using DemoAgent.Shared.Embeddings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DemoAgent.UnitTests.Ingestion;

public sealed class EmbeddingTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add((request, request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            return respond(request);
        }
    }

    private static HttpResponseMessage Vectors(HttpRequestMessage request, int dims, bool reverse = false)
    {
        using var doc = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result);
        var count = doc.RootElement.GetProperty("input").GetArrayLength();
        var data = Enumerable.Range(0, count).Select(i => new { index = i, embedding = Enumerable.Repeat((float)i, dims).ToArray() });
        var json = JsonSerializer.Serialize(new { data = reverse ? data.Reverse() : data });
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private static OpenAiCompatibleEmbeddingProvider Provider(Handler handler, int dims = 3, string? key = null) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://embed.test/") }, "ollama/bge-m3", "bge-m3", dims, key);

    [Fact]
    public async Task Http_provider_batches_orders_and_authenticates()
    {
        var handler = new Handler(r => Vectors(r, 3, reverse: true));
        var texts = Enumerable.Range(0, 20).Select(i => $"text {i}").ToList();

        var vectors = await Provider(handler, key: "sk-test").EmbedAsync(texts, default);

        Assert.Equal(20, vectors.Count);
        Assert.Equal(2, handler.Seen.Count);
        Assert.Equal(new Uri("http://embed.test/v1/embeddings"), handler.Seen[0].Request.RequestUri);
        Assert.Equal("Bearer sk-test", handler.Seen[0].Request.Headers.Authorization?.ToString());
        Assert.Contains("\"model\":\"bge-m3\"", handler.Seen[0].Body, StringComparison.Ordinal);
        Assert.Equal(5f, vectors[5][0]);
        Assert.Equal(3f, vectors[19][0]); // second batch restarts at index 0
    }

    [Fact]
    public async Task Http_provider_sends_no_key_for_ollama()
    {
        var handler = new Handler(r => Vectors(r, 3));
        await Provider(handler).EmbedAsync(["a"], default);
        Assert.Null(handler.Seen[0].Request.Headers.Authorization);
    }

    [Fact]
    public async Task Http_provider_reports_bad_answers_without_secrets()
    {
        var failing = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var error = await Assert.ThrowsAsync<EmbeddingException>(() => Provider(failing, key: "sk-secret").EmbedAsync(["a"], default));
        Assert.Equal("The embedding service answered 401.", error.Message);

        var wrongDims = new Handler(r => Vectors(r, 2));
        await Assert.ThrowsAsync<EmbeddingException>(() => Provider(wrongDims).EmbedAsync(["a"], default));

        var empty = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}") });
        await Assert.ThrowsAsync<EmbeddingException>(() => Provider(empty).EmbedAsync(["a"], default));
    }

    [Fact]
    public async Task Fake_is_deterministic_normalised_and_lexical()
    {
        var fake = new FakeEmbeddingProvider(256);
        var vectors = await fake.EmbedAsync(["SAML single sign-on", "saml single sign on", "invoice reminders", ""], default);

        Assert.Equal(vectors[0], fake.Embed("SAML single sign-on"));
        Assert.Equal(1.0, Math.Sqrt(vectors[0].Sum(v => (double)v * v)), 5);
        Assert.True(Cosine(vectors[0], vectors[1]) > 0.99);
        Assert.True(Cosine(vectors[0], vectors[2]) < 0.5);
        Assert.Equal(1f, vectors[3][0]);
        Assert.Equal("fake/hash", fake.Model);
        Assert.Throws<ArgumentOutOfRangeException>(() => new FakeEmbeddingProvider(0));
    }

    [Fact]
    public void Stored_vectors_are_zero_padded_and_keep_cosine()
    {
        var a = new float[] { 1, 2, 3 };
        var b = new float[] { 3, 2, 1 };

        var storedA = EmbeddingVectors.ToStored(a);
        var storedB = EmbeddingVectors.ToStored(b);

        Assert.Equal(EmbeddingVectors.StoredDimensions, storedA.Length);
        Assert.Equal(Cosine(a, b), Cosine(storedA, storedB), 6);
        var full = new float[EmbeddingVectors.StoredDimensions];
        Assert.Same(full, EmbeddingVectors.ToStored(full));
        Assert.Throws<ArgumentException>(() => EmbeddingVectors.ToStored(new float[EmbeddingVectors.StoredDimensions + 1]));
    }

    [Theory]
    [InlineData("test", null, null, "fake/hash")]
    [InlineData("test", "fake/hash", null, "fake/hash")]
    [InlineData("production", "ollama/bge-m3", null, "ollama/bge-m3")]
    [InlineData("production", "openai/text-embedding-3-small", "sk-test", "openai/text-embedding-3-small")]
    public void Setup_picks_the_configured_provider(string environment, string? model, string? key, string expected)
    {
        var provider = Build(environment, model, key, dims: "1024").GetRequiredService<IEmbeddingProvider>();
        Assert.Equal(expected, provider.Model);
        Assert.Equal(1024, provider.Dimensions);
    }

    [Theory]
    [InlineData("production", null, null, "1024", "EMBEDDING_MODEL is required")]
    [InlineData("production", "fake/hash", null, "1024", "local, dev and test only")]
    [InlineData("test", "openai/text-embedding-3-small", null, "1024", "OPENAI_API_KEY")]
    [InlineData("test", "vertex/x", null, "1024", "must be ollama")]
    [InlineData("test", "ollama/", null, "1024", "not valid")]
    [InlineData("test", "fake/hash", null, "2048", "EMBEDDING_DIM")]
    public void Setup_refuses_bad_configuration(string environment, string? model, string? key, string dims, string message)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Build(environment, model, key, dims));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    private static ServiceProvider Build(string environment, string? model, string? key, string dims)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DEPLOYMENT_ENVIRONMENT"] = environment, ["EMBEDDING_MODEL"] = model, ["OPENAI_API_KEY"] = key,
            ["EMBEDDING_DIM"] = dims, ["OLLAMA_BASE_URL"] = "http://ollama.test:11434",
        }).Build();
        return new ServiceCollection().AddDemoAgentEmbeddings(configuration).BuildServiceProvider();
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
