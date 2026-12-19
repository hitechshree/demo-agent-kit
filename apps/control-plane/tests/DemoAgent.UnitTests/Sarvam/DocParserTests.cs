extern alias ingestion;
using DemoAgent.Shared.Embeddings;
using DemoAgent.UnitTests.Ingestion;
using ingestion::DemoAgent.Ingestion;
using ingestion::DemoAgent.Ingestion.Chunking;
using ingestion::DemoAgent.Ingestion.Crawling;
using ingestion::DemoAgent.Ingestion.Data;
using ingestion::DemoAgent.Ingestion.DocAi;
using ingestion::DemoAgent.Ingestion.Jobs;
using ingestion::DemoAgent.Ingestion.Parsing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Sarvam;

public sealed class DocParserTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly string EnglishPage = string.Join(' ', Enumerable.Repeat("The Enterprise plan includes single sign-on.", 6));

    private readonly FakeDocAiClient _sarvam = new();
    private readonly FakeUsageStore _usage = new();

    private RoutingDocumentParser Router(Action<DocParserOptions>? configure = null)
    {
        var options = new DocParserOptions { Provider = "sarvam", SarvamApiKey = "k" };
        configure?.Invoke(options);
        return new RoutingDocumentParser(new LocalDocumentParser(), _sarvam, _usage, options, NullLogger<RoutingDocumentParser>.Instance);
    }

    private static DocumentInput Input(DocumentKind kind, byte[] bytes, string extension = ".pdf") =>
        new(Tenant, kind, bytes, $"tenant/{Tenant}/knowledge/{Guid.CreateVersion7()}{extension}", "Scan");

    [Fact]
    public async Task Text_pdfs_stay_local()
    {
        var document = await Router().ParseAsync(Input(DocumentKind.Pdf, SampleDocuments.Pdf(EnglishPage, EnglishPage)), default);
        Assert.Empty(_sarvam.Calls);
        Assert.Contains("single sign-on", document.Sections[0].Text, StringComparison.Ordinal);
        Assert.Empty(_usage.Pages);
    }

    [Fact]
    public async Task Scanned_pdfs_go_to_sarvam_and_count_pages()
    {
        var document = await Router().ParseAsync(Input(DocumentKind.Pdf, SampleDocuments.Pdf("", "")), default);
        var call = Assert.Single(_sarvam.Calls);
        Assert.EndsWith(".pdf", call.FileName, StringComparison.Ordinal);
        Assert.Null(call.Language);
        Assert.Equal(["Part 1"], document.Sections[0].HeadingPath);
        Assert.Equal("hi", LanguageTagger.Tag(document.Sections[0].Text));
        Assert.Equal(2, _usage.Pages[Tenant]);
    }

    [Fact]
    public async Task Configured_language_is_sent_and_short_text_pdfs_count_as_scans()
    {
        await Router(o => o.Language = "ta-IN").ParseAsync(Input(DocumentKind.Pdf, SampleDocuments.Pdf("Page 1")), default);
        Assert.Equal("ta-IN", _sarvam.Calls.Single().Language);
    }

    [Fact]
    public async Task Long_pdfs_are_sent_in_batches_of_twenty_pages()
    {
        var pages = Enumerable.Repeat("", 25).ToArray();
        _sarvam.Answer = i => new DocAiResult($"# Batch {i + 1}\n\nText of batch {i + 1}.", i == 0 ? 20 : 6);
        var document = await Router().ParseAsync(Input(DocumentKind.Pdf, SampleDocuments.Pdf(pages)), default);
        Assert.Equal(2, _sarvam.Calls.Count);
        Assert.Equal(["Batch 1", "Batch 2"], document.Sections.Select(s => s.HeadingPath[0]));
        Assert.Equal(26, _usage.Pages[Tenant]);
    }

    [Fact]
    public async Task Images_always_go_to_sarvam()
    {
        var document = await Router().ParseAsync(Input(DocumentKind.Image, [0x89, 0x50], ".png"), default);
        Assert.Single(_sarvam.Calls);
        Assert.NotEmpty(document.Sections);
        Assert.Equal(1, _usage.Pages[Tenant]);
    }

    [Fact]
    public async Task Other_formats_stay_local()
    {
        var document = await Router().ParseAsync(Input(DocumentKind.Markdown, "# Title\n\nBody text"u8.ToArray(), ".md"), default);
        Assert.Empty(_sarvam.Calls);
        Assert.Equal(["Title"], document.Sections[0].HeadingPath);
    }

    [Fact]
    public async Task Monthly_cap_keeps_local_text_or_fails_clearly()
    {
        _usage.Pages[Tenant] = 999;
        var router = Router(o => o.MonthlyPageCap = 1000);
        var local = await router.ParseAsync(Input(DocumentKind.Pdf, SampleDocuments.Pdf("Short page one", "Short page two")), default);
        Assert.Empty(_sarvam.Calls);
        Assert.Contains("Short page one", local.Sections[0].Text, StringComparison.Ordinal);

        var error = await Assert.ThrowsAsync<IngestionException>(() => router.ParseAsync(Input(DocumentKind.Pdf, SampleDocuments.Pdf("", "")), default));
        Assert.Contains("monthly page limit", error.Message, StringComparison.Ordinal);
        Assert.Single((await router.ParseAsync(Input(DocumentKind.Image, [1], ".jpg"), default)).Sections);
    }

    [Fact]
    public async Task Per_file_page_cap_and_disabled_cap_skip_sarvam()
    {
        var error = await Assert.ThrowsAsync<IngestionException>(() =>
            Router(o => o.MaxPagesPerFile = 2).ParseAsync(Input(DocumentKind.Pdf, SampleDocuments.Pdf("", "", "")), default));
        Assert.Contains("more than 2 pages", error.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<IngestionException>(() =>
            Router(o => o.MonthlyPageCap = 0).ParseAsync(Input(DocumentKind.Image, [1], ".png"), default));
        Assert.Empty(_sarvam.Calls);
    }

    [Fact]
    public async Task Sarvam_failures_fall_back_to_local_text()
    {
        _sarvam.Error = new DocAiException("Sarvam answered 402: the account has no credits left (top up; not retried).");
        var local = await Router().ParseAsync(Input(DocumentKind.Pdf, SampleDocuments.Pdf("Only a few words")), default);
        Assert.Contains("Only a few words", local.Sections[0].Text, StringComparison.Ordinal);

        var error = await Assert.ThrowsAsync<IngestionException>(() => Router().ParseAsync(Input(DocumentKind.Image, [1], ".png"), default));
        Assert.Contains("no credits", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Empty_sarvam_output_is_not_accepted()
    {
        _sarvam.Answer = _ => new DocAiResult("   ", 1);
        var error = await Assert.ThrowsAsync<IngestionException>(() => Router().ParseAsync(Input(DocumentKind.Image, [1], ".tiff"), default));
        Assert.Contains("found no text", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Decision_rules_use_characters_per_page_and_script()
    {
        var router = Router(o => (o.MinCharsPerPage, o.NonLatinPercent) = (100, 30));
        Assert.Equal("little text (scan)", router.Reason(150, 2, ScriptProfile.Of("x")));
        Assert.Null(router.Reason(250, 2, ScriptProfile.Of("Plain English text")));
        Assert.Equal("non-Latin script", router.Reason(250, 2, ScriptProfile.Of("यह हिंदी पाठ है and some English")));
    }

    [Theory]
    [InlineData("Plain English text only", "en-IN")]
    [InlineData("यह हिंदी में लिखा गया पाठ है", "hi-IN")]
    [InlineData("এটি বাংলা লেখা", "bn-IN")]
    [InlineData("இது தமிழ் உரை", "ta-IN")]
    [InlineData("یہ اردو ہے", "ur-IN")]
    [InlineData("Это русский текст", null)]
    [InlineData("12345 !!", null)]
    public void Script_profile_maps_the_dominant_script(string text, string? language)
    {
        var profile = ScriptProfile.Of(text);
        Assert.Equal(language, profile.DominantLanguage);
        Assert.InRange(profile.NonLatinShare, 0, 1);
    }

    [Fact]
    public async Task Local_parser_refuses_images_and_kinds_map_extensions()
    {
        var error = await Assert.ThrowsAsync<IngestionException>(() => new LocalDocumentParser().ParseAsync(Input(DocumentKind.Image, [1], ".png"), default));
        Assert.Contains("DOC_PARSER_PROVIDER=sarvam", error.Message, StringComparison.Ordinal);
        Assert.Equal(DocumentKind.Image, DocumentKinds.FromExtension("a/b.TIFF"));
        Assert.Equal(DocumentKind.Image, DocumentKinds.FromExtension("x.jpeg"));
        Assert.Equal("image/tiff", DocumentKinds.MediaTypeOf("x.tif"));
        Assert.Equal("image/jpeg", DocumentKinds.MediaTypeOf("x.jpg"));
        Assert.Equal("application/pdf", DocumentKinds.MediaTypeOf("x.pdf"));
        Assert.Equal("application/octet-stream", DocumentKinds.MediaTypeOf("x.bin"));
    }

    [Fact]
    public void Pdf_pages_counts_and_splits()
    {
        var pdf = SampleDocuments.Pdf("a", "b", "c");
        Assert.Equal(3, PdfPages.Count(pdf));
        Assert.Same(pdf, Assert.Single(PdfPages.Split(pdf, 3)));
        Assert.Equal([2, 1], PdfPages.Split(pdf, 2).Select(PdfPages.Count));
        Assert.Throws<IngestionException>(() => PdfPages.Count([1, 2, 3]));
        Assert.Throws<IngestionException>(() => PdfPages.Split([1, 2, 3], 2));
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>(values.Select(v => KeyValuePair.Create(v.Key, v.Value)))
        {
            ["DEPLOYMENT_ENVIRONMENT"] = "test",
            ["POSTGRES_CONNECTION"] = "Host=127.0.0.1;Port=1;Database=x;Username=demoagent_app;Password=unused",
            ["RABBITMQ_URL"] = "amqp://guest:guest@127.0.0.1:1/",
        }).Build();

    [Fact]
    public async Task Setup_selects_the_parser_from_doc_parser_provider()
    {
        var local = new ServiceCollection().AddLogging().AddIngestion(Config());
        await using (var provider = local.BuildServiceProvider())
        {
            Assert.IsType<LocalDocumentParser>(provider.GetRequiredService<IDocumentParser>());
            Assert.NotNull(provider.GetRequiredService<DocumentCollector>());
        }

        var sarvam = new ServiceCollection().AddLogging().AddIngestion(Config(("DOC_PARSER_PROVIDER", "Sarvam"), ("SARVAM_API_KEY", "k")));
        await using (var provider = sarvam.BuildServiceProvider())
        {
            Assert.IsType<RoutingDocumentParser>(provider.GetRequiredService<IDocumentParser>());
            Assert.IsType<SarvamDocAiClient>(provider.GetRequiredService<ISarvamDocAiClient>());
        }
    }

    [Theory]
    [InlineData("DOC_PARSER_PROVIDER", "azure", "local or sarvam")]
    [InlineData("SARVAM_API_KEY", "", "SARVAM_API_KEY")]
    [InlineData("SARVAM_DOC_MAX_PAGES_PER_FILE", "0", "SARVAM_DOC_MAX_PAGES_PER_FILE")]
    [InlineData("SARVAM_DOC_TIMEOUT_SECONDS", "5", "SARVAM_DOC_TIMEOUT_SECONDS")]
    [InlineData("DOC_PARSER_NON_LATIN_PERCENT", "0", "DOC_PARSER_NON_LATIN_PERCENT")]
    [InlineData("SARVAM_BASE_URL", "http://api.sarvam.ai", "https")]
    public void Setup_refuses_bad_parser_settings(string key, string value, string message)
    {
        var settings = new List<(string, string?)> { ("DOC_PARSER_PROVIDER", "sarvam"), ("SARVAM_API_KEY", "k") };
        settings.RemoveAll(s => s.Item1 == key);
        settings.Add((key, value));
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddIngestion(Config([.. settings])));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_uploaded_image_is_read_by_sarvam_chunked_and_embedded()
    {
        var root = Path.Combine(Path.GetTempPath(), "sarvam-" + Guid.CreateVersion7());
        try
        {
            var objects = new FileObjectStore(root);
            var key = $"tenant/{Tenant}/knowledge/{Guid.CreateVersion7()}.jpg";
            await objects.PutAsync(key, new MemoryStream([0xFF, 0xD8, 0xFF]), "image/jpeg", default);
            var source = new SourceRecord(Guid.CreateVersion7(), Tenant, "file", key, "Price list", [], [], 1);
            var store = new FakeStore(source);
            var fetcher = new FakeFetcher();
            var limits = new IngestionLimits();
            var collector = new DocumentCollector(new SiteCrawler(fetcher), new SitemapReader(fetcher), objects,
                new UrlPolicy(allowPrivate: true), limits, Router());
            var job = new IngestionJob(store, collector, new FakeEmbeddingProvider(64), new Chunker(), limits, NullLogger<IngestionJob>.Instance);

            await job.RunAsync(Tenant, source.Id, default);

            Assert.Equal("ready", store.Status);
            Assert.Contains(store.Chunks.Values, c => c.Chunk.Language == "hi");
            Assert.Equal(1, _usage.Pages[Tenant]);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
