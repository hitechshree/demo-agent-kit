extern alias ingestion;
extern alias postprocessing;
using DemoAgent.Shared.Embeddings;
using DemoAgent.Shared.Http;
using DemoAgent.UnitTests.Ingestion;
using ingestion::DemoAgent.Ingestion.DocAi;
using ingestion::DemoAgent.Ingestion.Fetching;
using Microsoft.Extensions.Logging.Abstractions;
using postprocessing::DemoAgent.PostProcessing.Llm;

namespace DemoAgent.UnitTests.Sarvam;

/// <summary>
/// Smoke tests against the real Sarvam API (ADR 0037). They spend credits, so they run only with LIVE_TESTS=1 and
/// SARVAM_API_KEY set (hard rule 11); otherwise they return at once. Cost per run: well under ₹2.
/// </summary>
[Trait("Category", "Live")]
public sealed class SarvamLiveTests
{
    private static string? Key => Environment.GetEnvironmentVariable("LIVE_TESTS") == "1"
        && Environment.GetEnvironmentVariable("SARVAM_API_KEY") is { Length: > 0 } key ? key : null;

    private static Uri BaseUri => DemoAgent.Shared.Sarvam.SarvamApi.BaseUri(Environment.GetEnvironmentVariable("SARVAM_BASE_URL"));

    [Fact]
    public async Task Embeddings_are_768_dimensional_and_rank_by_meaning_across_languages()
    {
        if (Key is not { } key)
        {
            return;
        }

        using var http = new HttpClient { BaseAddress = BaseUri, Timeout = TimeSpan.FromMinutes(1) };
        IEmbeddingProvider provider = new SarvamEmbeddingProvider(http, "embeddinggemma-2", 768, key, maxRetries: 2);
        var docs = await provider.EmbedAsync(["The Enterprise plan is priced per contract.", "Reports export to CSV."],
            EmbeddingPurpose.Document, default);
        var queries = await provider.EmbedAsync(["How much does the enterprise plan cost?", "एंटरप्राइज़ योजना की कीमत कितनी है?"],
            EmbeddingPurpose.Query, default);

        Assert.All(docs.Concat(queries), v => Assert.Equal(768, v.Length));
        Assert.All(queries, q => Assert.True(Dot(q, docs[0]) > Dot(q, docs[1])));
    }

    [Fact]
    public async Task Sarvam_105b_writes_json_in_hindi()
    {
        if (Key is not { } key)
        {
            return;
        }

        var endpoint = LlmEndpoint.FromSettings("sarvam/sarvam-105b", "x", null, key, BaseUri.ToString());
        var client = new OpenAiCompatibleLlmClient(new HttpClient { Timeout = TimeSpan.FromMinutes(2) }, endpoint, TransientHttpRetry.Create(2));
        var answer = await client.CompleteJsonAsync(
            [new LlmMessage("user", "Reply with only a JSON object {\"summary\": <one Hindi sentence about a product demo>}.")], default);

        Assert.Contains("summary", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Document_ai_reads_a_one_page_pdf()
    {
        if (Key is not { } key)
        {
            return;
        }

        var options = new DocParserOptions { Provider = "sarvam", SarvamApiKey = key, TimeoutSeconds = 300 };
        using var http = new HttpClient { BaseAddress = BaseUri, Timeout = TimeSpan.FromMinutes(2) };
        using var fetcher = new HttpResourceFetcher(new FetchLimits());
        var client = new SarvamDocAiClient(http, fetcher, options, TimeProvider.System, NullLogger<SarvamDocAiClient>.Instance);

        var result = await client.ParseAsync(SampleDocuments.Pdf("Enterprise plan: single sign-on and audit logs."), "live.pdf", "en-IN", default);

        Assert.Contains("single sign-on", result.Markdown, StringComparison.OrdinalIgnoreCase);
    }

    private static double Dot(float[] a, float[] b) => a.Zip(b, (x, y) => (double)x * y).Sum();
}
