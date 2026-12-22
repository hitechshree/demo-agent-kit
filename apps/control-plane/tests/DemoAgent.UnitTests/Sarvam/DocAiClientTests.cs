extern alias ingestion;
using System.Net;
using DemoAgent.Shared.Sarvam;
using DemoAgent.UnitTests.Ingestion;
using ingestion::DemoAgent.Ingestion.DocAi;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Sarvam;

public sealed class DocAiClientTests
{
    private const string Key = "test-sarvam-key";
    private const string Download = "https://files.sarvam.test/out.zip?sig=abc";

    private static DocParserOptions Options(int timeoutSeconds = 60) => new()
    {
        Provider = "sarvam", SarvamApiKey = Key, MaxRetries = 2, TimeoutSeconds = timeoutSeconds,
        PollInitial = TimeSpan.FromMilliseconds(1), PollMax = TimeSpan.FromMilliseconds(5), RetryBaseDelay = TimeSpan.FromMilliseconds(1),
    };

    private static SarvamDocAiClient Client(ScriptedHandler handler, FakeFetcher fetcher, DocParserOptions? options = null) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://api.sarvam.test/") }, fetcher, options ?? Options(),
            TimeProvider.System, NullLogger<SarvamDocAiClient>.Instance);

    private static FakeFetcher Zip() => new FakeFetcher().Add(Download, "application/zip", ResultZips.Build(
        ("manifest.json", "{}"),
        ("scan.pdf/scan.md", "# बिल\n\n<table><tr><td>कुल</td><td>&#8377;500</td></tr></table>"),
        ("scan.pdf/metadata/page_001.json", "{\"blocks\":[]}")));

    [Fact]
    public async Task Parse_job_submits_polls_and_downloads_markdown()
    {
        var handler = new ScriptedHandler()
            .Then(HttpStatusCode.OK, """{"job_id":"019fb81e-2543","status":"pending"}""")
            .Then(HttpStatusCode.OK, """{"status":"pending"}""")
            .Then(HttpStatusCode.OK, """{"status":"running","usage":{"pages_total":2,"pages_processed":1}}""")
            .Then(HttpStatusCode.OK, """{"status":"completed","usage":{"pages_total":2,"pages_processed":2}}""")
            .Then(HttpStatusCode.OK, $$"""{"method":"GET","url":"{{Download}}"}""");
        var fetcher = Zip();

        var result = await Client(handler, fetcher).ParseAsync([1, 2, 3], "scan.pdf", "hi-IN", default);

        Assert.Equal(2, result.Pages);
        Assert.Contains("# बिल", result.Markdown, StringComparison.Ordinal);
        Assert.Contains("कुल", result.Markdown, StringComparison.Ordinal);
        Assert.Contains("₹500", result.Markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("<td>", result.Markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("blocks", result.Markdown, StringComparison.Ordinal);

        var submit = handler.Seen[0];
        Assert.Equal(HttpMethod.Post, submit.Method);
        Assert.Equal("https://api.sarvam.test/doc-ai/v1/job/parse", submit.Uri.ToString());
        Assert.Contains("name=output_format", submit.Body, StringComparison.Ordinal);
        Assert.Contains("md", submit.Body, StringComparison.Ordinal);
        Assert.Contains("hi-IN", submit.Body, StringComparison.Ordinal);
        Assert.Contains("filename=scan.pdf", submit.Body, StringComparison.Ordinal);
        Assert.True(submit.Headers.ContainsKey("Idempotency-Key"));
        Assert.All(handler.Seen, s => Assert.Equal(Key, s.Headers[SarvamApi.KeyHeader]));
        Assert.Equal("https://api.sarvam.test/doc-ai/v1/job/019fb81e-2543/status", handler.Seen[1].Uri.ToString());
        Assert.Equal("https://api.sarvam.test/doc-ai/v1/job/019fb81e-2543/download-url", handler.Seen[^1].Uri.ToString());
        Assert.Equal(new Uri(Download), fetcher.Requested.Single());
    }

    [Fact]
    public async Task Retried_submit_keeps_its_idempotency_key_and_language_is_optional()
    {
        var handler = new ScriptedHandler()
            .Then(HttpStatusCode.TooManyRequests, "{}", TimeSpan.FromMilliseconds(1))
            .Then(HttpStatusCode.OK, """{"job_id":"j1"}""")
            .Then(HttpStatusCode.OK, """{"status":"partially_completed"}""")
            .Then(HttpStatusCode.OK, $$"""{"url":"{{Download}}"}""");

        var result = await Client(handler, Zip()).ParseAsync([1], "scan.png", null, default);

        Assert.Equal(0, result.Pages);
        Assert.Equal(handler.Seen[0].Headers["Idempotency-Key"], handler.Seen[1].Headers["Idempotency-Key"]);
        Assert.DoesNotContain("name=language", handler.Seen[1].Body, StringComparison.Ordinal);
        Assert.Contains("image/png", handler.Seen[1].Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.PaymentRequired, "no credits")]
    [InlineData(HttpStatusCode.Forbidden, "SARVAM_API_KEY")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "too large")]
    [InlineData(HttpStatusCode.BadRequest, "not accepted")]
    [InlineData(HttpStatusCode.NotFound, "HTTP 404")]
    public async Task Api_errors_become_safe_messages_without_retrying(HttpStatusCode status, string message)
    {
        var handler = new ScriptedHandler().Then(status).Then(HttpStatusCode.OK, """{"job_id":"j1"}""");
        var error = await Assert.ThrowsAsync<DocAiException>(() => Client(handler, Zip()).ParseAsync([1], "a.pdf", null, default));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, error.Message, StringComparison.Ordinal);
        Assert.Single(handler.Seen);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("rejected")]
    public async Task Failed_jobs_are_reported(string state)
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, """{"job_id":"j1"}""").Then(HttpStatusCode.OK, $$"""{"status":"{{state}}"}""");
        var error = await Assert.ThrowsAsync<DocAiException>(() => Client(handler, Zip()).ParseAsync([1], "a.pdf", null, default));
        Assert.Contains(state, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"status":"pending"}""")]
    [InlineData("""{"job_id":"../../admin"}""")]
    [InlineData("not json")]
    public async Task Unusable_submit_answers_are_refused(string body)
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, body);
        await Assert.ThrowsAsync<DocAiException>(() => Client(handler, Zip()).ParseAsync([1], "a.pdf", null, default));
    }

    [Theory]
    [InlineData("""{"url":"http://files.sarvam.test/out.zip"}""")]
    [InlineData("""{"url":"https://user:pw@files.sarvam.test/out.zip"}""")]
    [InlineData("""{}""")]
    public async Task Download_links_must_be_plain_https(string body)
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, """{"job_id":"j1"}""").Then(HttpStatusCode.OK, """{"status":"completed"}""")
            .Then(HttpStatusCode.OK, body);
        await Assert.ThrowsAsync<DocAiException>(() => Client(handler, Zip()).ParseAsync([1], "a.pdf", null, default));
    }

    [Fact]
    public async Task Download_failures_and_unreachable_api_are_doc_ai_errors()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, """{"job_id":"j1"}""").Then(HttpStatusCode.OK, """{"status":"completed"}""")
            .Then(HttpStatusCode.OK, $$"""{"url":"{{Download}}"}""");
        var error = await Assert.ThrowsAsync<DocAiException>(() => Client(handler, new FakeFetcher()).ParseAsync([1], "a.pdf", null, default));
        Assert.Contains("downloaded", error.Message, StringComparison.Ordinal);

        var down = new ScriptedHandler { Fallback = _ => throw new HttpRequestException("refused") };
        await Assert.ThrowsAsync<DocAiException>(() => Client(down, Zip()).ParseAsync([1], "a.pdf", null, default));
        Assert.Equal(3, down.Seen.Count);
    }

    [Fact]
    public async Task A_job_that_never_finishes_times_out()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, """{"job_id":"j1"}""");
        handler.Fallback = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"running"}""") };
        var error = await Assert.ThrowsAsync<DocAiException>(() => Client(handler, Zip(), Options(timeoutSeconds: 1)).ParseAsync([1], "a.pdf", null, default));
        Assert.Contains("within 1 s", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_turned_into_a_timeout()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, """{"job_id":"j1"}""");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(handler, Zip()).ParseAsync([1], "a.pdf", null, cts.Token));
    }

    [Fact]
    public void Result_archives_are_checked()
    {
        Assert.Throws<DocAiException>(() => DocAiOutput.Markdown("# plain"u8.ToArray()));
        Assert.Throws<DocAiException>(() => DocAiOutput.Markdown(ResultZips.Build(("manifest.json", "{}"))));
        Assert.Throws<DocAiException>(() => DocAiOutput.Markdown([.. "PK"u8.ToArray(), 1, 2, 3]));
        var many = Enumerable.Range(0, DocAiOutput.MaxEntries + 1).Select(i => ($"p{i}.md", "x")).ToArray();
        Assert.Throws<DocAiException>(() => DocAiOutput.Markdown(ResultZips.Build(many)));
        var ordered = DocAiOutput.Markdown(ResultZips.Build(("b/b.md", "second"), ("a/a.md", "first<br/>line")));
        Assert.True(ordered.IndexOf("first", StringComparison.Ordinal) < ordered.IndexOf("second", StringComparison.Ordinal));
        Assert.Equal("a\n b  &", DocAiOutput.Clean("a<br><b>b</b> &amp;"));
    }
}
