using System.Net;
using System.Text.Json;
using DemoAgent.Shared.Embeddings;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Sarvam;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Polly;

namespace DemoAgent.UnitTests.Sarvam;

public sealed class SharedSarvamTests
{
    private const string Key = "test-sarvam-key";

    private static string Vectors(int count, int dims, int start = 0) => JsonSerializer.Serialize(new
    {
        data = Enumerable.Range(0, count).Reverse().Select(i => new { index = i, embedding = Enumerable.Repeat((float)(start + i), dims) }),
    });

    private static SarvamEmbeddingProvider Provider(ScriptedHandler handler, int retries = 2) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.sarvam.test/") }, "embeddinggemma-2", 768, Key, retries,
            TimeSpan.FromMilliseconds(1));

    [Fact]
    public async Task Sarvam_embeddings_use_v2_path_subscription_key_and_task_prefixes()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, Vectors(2, 768)).Then(HttpStatusCode.OK, Vectors(1, 768, 5));
        var provider = Provider(handler);

        var documents = await provider.EmbedAsync(["Pricing > Plans\nEnterprise", "दूसरा"], default);
        var query = await ((IEmbeddingProvider)provider).EmbedAsync(["how much?"], EmbeddingPurpose.Query, default);

        Assert.Equal("sarvam/embeddinggemma-2", provider.Model);
        Assert.Equal(768, provider.Dimensions);
        Assert.Equal([0f, 1f], documents.Select(v => v[0]));
        Assert.Equal(5f, query[0][0]);
        var first = handler.Seen[0];
        Assert.Equal("https://api.sarvam.test/v2/embeddings", first.Uri.ToString());
        Assert.Equal(Key, first.Headers[SarvamApi.KeyHeader]);
        Assert.False(first.Headers.ContainsKey("Authorization"));
        using var body = JsonDocument.Parse(first.Body);
        Assert.Equal("embeddinggemma-2", body.RootElement.GetProperty("model").GetString());
        Assert.StartsWith(SarvamEmbeddingProvider.DocumentPrefix, body.RootElement.GetProperty("input")[0].GetString(), StringComparison.Ordinal);
        Assert.Contains(SarvamEmbeddingProvider.QueryPrefix + "how much?", handler.Seen[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sarvam_embeddings_cut_overlong_inputs()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, Vectors(1, 768));
        await Provider(handler).EmbedAsync([new string('a', SarvamEmbeddingProvider.MaxInputChars + 500)], default);
        using var body = JsonDocument.Parse(handler.Seen.Single().Body);
        Assert.Equal(SarvamEmbeddingProvider.DocumentPrefix.Length + SarvamEmbeddingProvider.MaxInputChars,
            body.RootElement.GetProperty("input")[0].GetString()!.Length);
    }

    [Fact]
    public async Task Sarvam_embeddings_retry_transient_errors_but_not_402()
    {
        var retried = new ScriptedHandler().Then(HttpStatusCode.ServiceUnavailable).Then(HttpStatusCode.TooManyRequests)
            .Then(HttpStatusCode.OK, Vectors(1, 768));
        Assert.Single(await Provider(retried).EmbedAsync(["x"], default));
        Assert.Equal(3, retried.Seen.Count);

        var broke = new ScriptedHandler().Then(HttpStatusCode.PaymentRequired).Then(HttpStatusCode.OK, Vectors(1, 768));
        var error = await Assert.ThrowsAsync<EmbeddingException>(() => Provider(broke).EmbedAsync(["x"], default));
        Assert.Contains("402", error.Message, StringComparison.Ordinal);
        Assert.Single(broke.Seen);
        Assert.DoesNotContain(Key, error.Message, StringComparison.Ordinal);

        var exhausted = new ScriptedHandler().Then(HttpStatusCode.BadGateway).Then(HttpStatusCode.BadGateway).Then(HttpStatusCode.BadGateway);
        var last = await Assert.ThrowsAsync<EmbeddingException>(() => Provider(exhausted).EmbedAsync(["x"], default));
        Assert.Contains("502", last.Message, StringComparison.Ordinal);
        Assert.Equal(3, exhausted.Seen.Count);

        var unreachable = new ScriptedHandler().ThenThrow(new HttpRequestException("down")).ThenThrow(new HttpRequestException("down"));
        await Assert.ThrowsAsync<EmbeddingException>(() => Provider(unreachable, retries: 1).EmbedAsync(["x"], default));
        Assert.Equal(2, unreachable.Seen.Count);
    }

    [Fact]
    public async Task Sarvam_embeddings_check_the_vector_size()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, Vectors(1, 1024));
        await Assert.ThrowsAsync<EmbeddingException>(() => Provider(handler).EmbedAsync(["x"], default));
        Assert.Equal(1536, EmbeddingVectors.ToStored(new float[768]).Length);
    }

    [Fact]
    public async Task Default_purpose_overload_delegates_for_other_providers()
    {
        var fake = new FakeEmbeddingProvider(8);
        var vectors = await ((IEmbeddingProvider)fake).EmbedAsync(["a b"], EmbeddingPurpose.Query, default);
        Assert.Equal(fake.Embed("a b"), vectors[0]);
        Assert.Contains("v1/embeddings", new EmbeddingEndpoint("v1/embeddings", "secret", null).ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", new EmbeddingEndpoint("v1/embeddings", "secret", null).ToString(), StringComparison.Ordinal);
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>(values.Select(v => KeyValuePair.Create(v.Key, v.Value))) { ["DEPLOYMENT_ENVIRONMENT"] = "test" })
            .Build();

    [Fact]
    public void Embedding_setup_registers_sarvam_with_key_and_768_dimensions()
    {
        var services = new ServiceCollection();
        services.AddDemoAgentEmbeddings(Config(("EMBEDDING_MODEL", "sarvam/embeddinggemma-2"), ("EMBEDDING_DIM", "768"),
            ("SARVAM_API_KEY", Key)));
        using var provider = services.BuildServiceProvider();
        var embeddings = provider.GetRequiredService<IEmbeddingProvider>();
        Assert.IsType<SarvamEmbeddingProvider>(embeddings);
        Assert.Equal("sarvam/embeddinggemma-2", embeddings.Model);
    }

    [Theory]
    [InlineData(null, "768", "", "SARVAM_API_KEY")]
    [InlineData(Key, "1024", "", "EMBEDDING_DIM=768")]
    [InlineData(Key, "768", "http://api.sarvam.ai", "https")]
    [InlineData(Key, "768", "ftp://x", "https")]
    public void Embedding_setup_refuses_bad_sarvam_settings(string? key, string dims, string baseUrl, string message)
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddDemoAgentEmbeddings(Config(
            ("EMBEDDING_MODEL", "sarvam/embeddinggemma-2"), ("EMBEDDING_DIM", dims), ("SARVAM_API_KEY", key), ("SARVAM_BASE_URL", baseUrl))));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        if (key is not null)
        {
            Assert.DoesNotContain(key, error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Embedding_setup_refuses_bad_sarvam_model_and_retries()
    {
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddDemoAgentEmbeddings(Config(
            ("EMBEDDING_MODEL", "sarvam/"), ("EMBEDDING_DIM", "768"), ("SARVAM_API_KEY", Key))));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddDemoAgentEmbeddings(Config(
            ("EMBEDDING_MODEL", "sarvam/embeddinggemma-2"), ("EMBEDDING_DIM", "768"), ("SARVAM_API_KEY", Key), ("SARVAM_MAX_RETRIES", "11"))));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddDemoAgentEmbeddings(Config(("EMBEDDING_MODEL", "cohere/x"))));
    }

    [Fact]
    public void Sarvam_base_url_allows_https_and_loopback_http_only()
    {
        Assert.Equal("https://api.sarvam.ai/", SarvamApi.BaseUri(null).ToString());
        Assert.Equal("https://proxy.example/sarvam/", SarvamApi.BaseUri("https://proxy.example/sarvam").ToString());
        Assert.Equal("http://127.0.0.1:9000/", SarvamApi.BaseUri("http://127.0.0.1:9000").ToString());
        Assert.Throws<InvalidOperationException>(() => SarvamApi.BaseUri("https://user:pw@api.sarvam.ai"));
        Assert.Throws<InvalidOperationException>(() => SarvamApi.BaseUri("not a url"));
        Assert.Equal("k", SarvamApi.RequireKey(" k ", "x"));
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.GatewayTimeout, true)]
    [InlineData(HttpStatusCode.PaymentRequired, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.NotImplemented, false)]
    public void Transient_statuses_are_classified(HttpStatusCode status, bool transient) =>
        Assert.Equal(transient, TransientHttpRetry.IsTransient(status));

    [Fact]
    public void Retry_after_is_honoured_only_when_short()
    {
        using var shortWait = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        shortWait.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
        using var longWait = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        longWait.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(5));
        using var dated = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        dated.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(10));

        Assert.Equal(TimeSpan.FromSeconds(2), TransientHttpRetry.RetryAfter(shortWait));
        Assert.Null(TransientHttpRetry.RetryAfter(longWait));
        Assert.NotNull(TransientHttpRetry.RetryAfter(dated));
        Assert.Null(TransientHttpRetry.RetryAfter(null));
    }

    [Fact]
    public void Retry_decision_covers_exceptions_and_cancellation()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.True(TransientHttpRetry.ShouldRetry(Outcome.FromException<HttpResponseMessage>(new HttpRequestException()), default));
        Assert.True(TransientHttpRetry.ShouldRetry(Outcome.FromException<HttpResponseMessage>(new TaskCanceledException()), default));
        Assert.False(TransientHttpRetry.ShouldRetry(Outcome.FromException<HttpResponseMessage>(new TaskCanceledException()), cancelled.Token));
        Assert.False(TransientHttpRetry.ShouldRetry(Outcome.FromException<HttpResponseMessage>(new InvalidOperationException()), default));
        Assert.Same(ResiliencePipeline<HttpResponseMessage>.Empty, TransientHttpRetry.Create(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => TransientHttpRetry.Create(-1));
    }
}
