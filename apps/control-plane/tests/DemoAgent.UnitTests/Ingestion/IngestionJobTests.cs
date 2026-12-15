extern alias ingestion;
using ingestion::DemoAgent.Ingestion.Chunking;
using ingestion::DemoAgent.Ingestion.Crawling;
using ingestion::DemoAgent.Ingestion.Data;
using ingestion::DemoAgent.Ingestion.Jobs;
using ingestion::DemoAgent.Ingestion.Messaging;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Embeddings;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Ingestion;

public sealed class IngestionJobTests : IDisposable
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "da-ingest-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FileObjectStore _objects;

    public IngestionJobTests() => _objects = new FileObjectStore(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class CountingEmbeddings(int dimensions) : IEmbeddingProvider
    {
        private readonly FakeEmbeddingProvider _inner = new(dimensions);

        public int Calls { get; private set; }

        public int Texts { get; private set; }

        public Exception? Failure { get; set; }

        public bool WrongCount { get; set; }

        public string Model => _inner.Model;

        public int Dimensions => _inner.Dimensions;

        public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
        {
            Calls++;
            Texts += texts.Count;
            if (Failure is not null)
            {
                throw Failure;
            }

            var vectors = await _inner.EmbedAsync(texts, ct);
            return WrongCount ? [.. vectors.Skip(1)] : vectors;
        }
    }

    private static SourceRecord Source(string type, string uri, int maxPages = 10, string[]? exclude = null) =>
        new(Guid.CreateVersion7(), Tenant, type, uri, "Sample", [], exclude ?? [], maxPages);

    private async Task<SourceRecord> FileSourceAsync(string extension, byte[] content)
    {
        var source = Source("file", $"tenant/{Tenant}/knowledge/{Guid.CreateVersion7()}{extension}");
        await _objects.PutAsync(source.Uri, new MemoryStream(content), "application/octet-stream", default);
        return source;
    }

    private IngestionJob Job(FakeStore store, IEmbeddingProvider embeddings, FakeFetcher? fetcher = null, IngestionLimits? limits = null)
    {
        fetcher ??= new FakeFetcher();
        limits ??= new IngestionLimits();
        var collector = new DocumentCollector(new SiteCrawler(fetcher), new SitemapReader(fetcher), _objects,
            new UrlPolicy(allowPrivate: true), limits);
        return new IngestionJob(store, collector, embeddings, new Chunker(), limits, NullLogger<IngestionJob>.Instance);
    }

    [Fact]
    public async Task File_source_is_chunked_embedded_stored_and_marked_ready()
    {
        var source = await FileSourceAsync(".md", File.ReadAllBytes(SampleDocuments.DataPath("pricing.md")));
        var store = new FakeStore(source);
        var embeddings = new CountingEmbeddings(1024);

        await Job(store, embeddings).RunAsync(Tenant, source.Id, default);

        Assert.Equal("ready", store.Status);
        Assert.Equal(4, store.Chunks.Count);
        Assert.All(store.Chunks.Values, c => Assert.Equal(EmbeddingVectors.StoredDimensions, c.Embedding.Length));
        Assert.All(store.Chunks.Values, c => Assert.Equal(0f, c.Embedding[1500]));
        Assert.Equal(4, embeddings.Texts);
    }

    [Fact]
    public async Task Re_ingesting_unchanged_content_embeds_nothing_new()
    {
        var source = await FileSourceAsync(".txt", File.ReadAllBytes(SampleDocuments.DataPath("faq.txt")));
        var store = new FakeStore(source);
        var embeddings = new CountingEmbeddings(64);
        var job = Job(store, embeddings);
        await job.RunAsync(Tenant, source.Id, default);
        var before = store.Chunks.Keys.ToHashSet();

        store.Requeue();
        await job.RunAsync(Tenant, source.Id, default);

        Assert.Equal("ready", store.Status);
        Assert.Equal(1, embeddings.Calls);
        Assert.Equal(before, store.Chunks.Keys.ToHashSet());
    }

    [Fact]
    public async Task Changed_content_replaces_old_chunks()
    {
        var source = await FileSourceAsync(".txt", "Old text about invoices and billing."u8.ToArray());
        var store = new FakeStore(source);
        var job = Job(store, new CountingEmbeddings(64));
        await job.RunAsync(Tenant, source.Id, default);

        await _objects.PutAsync(source.Uri, new MemoryStream("New text about refunds and support."u8.ToArray()), "text/plain", default);
        store.Requeue();
        await job.RunAsync(Tenant, source.Id, default);

        var chunk = Assert.Single(store.Chunks.Values);
        Assert.Contains("refunds", chunk.Chunk.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Website_source_is_crawled()
    {
        var source = Source("url", "http://site.test/index.html", exclude: ["/private/**"]);
        var fetcher = new FakeFetcher()
            .Add("http://site.test/index.html", "text/html", File.ReadAllText(SampleDocuments.DataPath("site", "index.html")))
            .Add("http://site.test/pricing.html", "text/html", File.ReadAllText(SampleDocuments.DataPath("site", "pricing.html")));
        var store = new FakeStore(source);

        await Job(store, new CountingEmbeddings(64), fetcher).RunAsync(Tenant, source.Id, default);

        Assert.Equal("ready", store.Status);
        Assert.Contains(store.Chunks.Values, c => c.Chunk.Text.Contains("SAML", StringComparison.Ordinal));
        Assert.Contains(store.Chunks.Values, c => c.Chunk.DocUri == "http://site.test/pricing.html");
    }

    [Fact]
    public async Task Sitemap_source_is_read()
    {
        var source = Source("sitemap", "http://site.test/sitemap.xml");
        var fetcher = new FakeFetcher()
            .Add("http://site.test/sitemap.xml", "application/xml",
                File.ReadAllText(SampleDocuments.DataPath("site", "sitemap.xml")).Replace("{base}", "http://site.test", StringComparison.Ordinal))
            .Add("http://site.test/security.html", "text/html", File.ReadAllText(SampleDocuments.DataPath("site", "security.html")));
        var store = new FakeStore(source);

        await Job(store, new CountingEmbeddings(64), fetcher).RunAsync(Tenant, source.Id, default);

        Assert.Equal("ready", store.Status);
        Assert.All(store.Chunks.Values, c => Assert.Equal("http://site.test/security.html", c.Chunk.DocUri));
    }

    [Theory]
    [InlineData("url", "http://site.test/nothing", "No readable text was found: HTTP 404.")]
    [InlineData("url", "ftp://site.test/x", "The source URL is not allowed.")]
    [InlineData("rss", "http://site.test/x", "Unknown source type.")]
    [InlineData("file", "tenant/someone-else/knowledge/x.md", "not in the tenant's knowledge store")]
    [InlineData("file", "TENANT/x.exe", "not in the tenant's knowledge store")]
    public async Task Bad_sources_are_marked_error_with_a_safe_message(string type, string uri, string message)
    {
        var source = Source(type, uri);
        var store = new FakeStore(source);

        await Job(store, new CountingEmbeddings(64)).RunAsync(Tenant, source.Id, default);

        Assert.Equal("error", store.Status);
        Assert.Contains(message, store.LastError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".exe", "Unsupported file type.")]
    [InlineData(".html", "Unsupported file type.")]
    public async Task Unsupported_uploads_fail(string extension, string message)
    {
        var source = await FileSourceAsync(extension, [1, 2, 3]);
        var store = new FakeStore(source);

        await Job(store, new CountingEmbeddings(64)).RunAsync(Tenant, source.Id, default);

        Assert.Equal(message, store.LastError);
    }

    [Fact]
    public async Task Missing_empty_or_oversized_files_fail()
    {
        var missing = Source("file", $"tenant/{Tenant}/knowledge/gone.md");
        var missingStore = new FakeStore(missing);
        await Job(missingStore, new CountingEmbeddings(8)).RunAsync(Tenant, missing.Id, default);
        Assert.Equal("The uploaded file is missing.", missingStore.LastError);

        var empty = await FileSourceAsync(".txt", "   \n\n  "u8.ToArray());
        var emptyStore = new FakeStore(empty);
        await Job(emptyStore, new CountingEmbeddings(8)).RunAsync(Tenant, empty.Id, default);
        Assert.Equal("No readable text was found.", emptyStore.LastError);

        var big = await FileSourceAsync(".txt", new byte[200_000]);
        var bigStore = new FakeStore(big);
        await Job(bigStore, new CountingEmbeddings(8), limits: new IngestionLimits { MaxFileBytes = 100_000 })
            .RunAsync(Tenant, big.Id, default);
        Assert.Equal("The file is too large.", bigStore.LastError);
    }

    [Fact]
    public async Task Too_many_chunks_fail_before_embedding()
    {
        var source = await FileSourceAsync(".md", File.ReadAllBytes(SampleDocuments.DataPath("pricing.md")));
        var store = new FakeStore(source);
        var embeddings = new CountingEmbeddings(8);

        await Job(store, embeddings, limits: new IngestionLimits { MaxChunksPerSource = 2 }).RunAsync(Tenant, source.Id, default);

        Assert.Contains("more than 2 chunks", store.LastError, StringComparison.Ordinal);
        Assert.Equal(0, embeddings.Calls);
    }

    [Fact]
    public async Task Embedding_failures_and_bad_answers_mark_error()
    {
        var source = await FileSourceAsync(".txt", "Some text about invoices."u8.ToArray());
        var store = new FakeStore(source);
        await Job(store, new CountingEmbeddings(8) { Failure = new EmbeddingException("The embedding service answered 500.") })
            .RunAsync(Tenant, source.Id, default);
        Assert.Equal("Embedding failed: The embedding service answered 500.", store.LastError);

        store.Requeue();
        await Job(store, new CountingEmbeddings(8) { WrongCount = true }).RunAsync(Tenant, source.Id, default);
        Assert.Contains("wrong number of vectors", store.LastError, StringComparison.Ordinal);

        store.Requeue();
        await Job(store, new CountingEmbeddings(8) { Failure = new InvalidOperationException("secret detail") })
            .RunAsync(Tenant, source.Id, default);
        Assert.Equal("Ingestion failed unexpectedly; try again.", store.LastError);
    }

    [Fact]
    public async Task A_slow_job_times_out_but_shutdown_is_rethrown()
    {
        var source = await FileSourceAsync(".txt", "Some text about invoices."u8.ToArray());
        var store = new FakeStore(source);
        var limits = new IngestionLimits { JobTimeout = TimeSpan.FromMilliseconds(1) };
        var slow = new CountingEmbeddings(8) { Failure = new OperationCanceledException() };
        await Job(store, slow, limits: limits).RunAsync(Tenant, source.Id, default);
        Assert.StartsWith("Ingestion took longer than", store.LastError, StringComparison.Ordinal);

        store.Requeue();
        using var shutdown = new CancellationTokenSource();
        await shutdown.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Job(store, new CountingEmbeddings(8)).RunAsync(Tenant, source.Id, shutdown.Token));
    }

    [Fact]
    public async Task Unclaimable_or_deleted_sources_are_skipped()
    {
        var embeddings = new CountingEmbeddings(8);
        await Job(new FakeStore(null), embeddings).RunAsync(Tenant, Guid.CreateVersion7(), default);
        Assert.Equal(0, embeddings.Calls);

        var source = await FileSourceAsync(".txt", "Some text about invoices."u8.ToArray());
        var store = new FakeStore(source) { Deleted = true };
        await Job(store, embeddings).RunAsync(Tenant, source.Id, default);
        Assert.Equal("ingesting", store.Status);
        Assert.Empty(store.Chunks);
    }

    [Fact]
    public void Deduplicate_keeps_the_first_of_each_hash()
    {
        var a = new ChunkText("u1", null, [], "same", 1, null, Chunker.Hash("same"));
        var b = a with { DocUri = "u2" };

        Assert.Equal("u1", Assert.Single(IngestionJob.Deduplicate([a, b])).DocUri);
    }

    [Fact]
    public async Task Handler_runs_the_job_for_the_message_tenant_and_source()
    {
        var source = await FileSourceAsync(".txt", "Handler text about invoices."u8.ToArray());
        var store = new FakeStore(source);
        var handler = new IngestKnowledgeSourceHandler(Job(store, new CountingEmbeddings(8)));

        await handler.HandleAsync(Message(Tenant, source.Id), default);
        Assert.Equal("ready", store.Status);

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(Message(Guid.Empty, source.Id), default));
    }

    private static IngestKnowledgeSource Message(Guid tenant, Guid source) =>
        new(correlationId: source, messageId: Guid.CreateVersion7(), schemaVersion: 1, sentAt: DateTimeOffset.UtcNow,
            sourceId: source, tenantId: tenant);
}
