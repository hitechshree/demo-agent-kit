extern alias ingestion;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Storage;
using ingestion::DemoAgent.Ingestion;
using ingestion::DemoAgent.Ingestion.Data;
using ingestion::DemoAgent.Ingestion.Messaging;
using ingestion::DemoAgent.Ingestion.Slides;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Slides;

/// <summary>The deck render job with fakes (ADR 0032): converter, renderer and store are in memory.</summary>
public sealed class DeckRenderJobTests : IDisposable
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "da-deck-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FileObjectStore _objects;

    public DeckRenderJobTests() => _objects = new FileObjectStore(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FakeDeckStore(DeckRecord? deck, int previousCount = 0) : IDeckStore
    {
        public string Status { get; private set; } = deck is null ? "missing" : "pending";

        public string? LastError { get; private set; }

        public IReadOnlyList<NewSlide> Slides { get; private set; } = [];

        public bool Deleted { get; set; }

        public Task<DeckRecord?> ClaimAsync(Guid tenantId, Guid deckId, CancellationToken ct)
        {
            if (deck is null || deck.TenantId != tenantId || deck.Id != deckId || Status is not ("pending" or "rendering"))
            {
                return Task.FromResult<DeckRecord?>(null);
            }

            Status = "rendering";
            return Task.FromResult<DeckRecord?>(deck);
        }

        public Task<int?> ReplaceSlidesAsync(Guid tenantId, Guid deckId, IReadOnlyList<NewSlide> slides, CancellationToken ct)
        {
            if (Deleted)
            {
                return Task.FromResult<int?>(null);
            }

            Slides = slides;
            Status = "ready";
            return Task.FromResult<int?>(previousCount);
        }

        public Task FailAsync(Guid tenantId, Guid deckId, string error, CancellationToken ct)
        {
            Status = "error";
            LastError = error;
            return Task.CompletedTask;
        }
    }

    /// <summary>Pages are the PDF's bytes split on '|'; each PNG is "png:" + page text.</summary>
    private sealed class FakeRenderer : ISlideRenderer
    {
        public Exception? Failure { get; init; }

        public int PageCount(byte[] pdf) => Failure is IngestionException e ? throw e : Pages(pdf).Length;

        public byte[] RenderPng(byte[] pdf, int pageIndex, CancellationToken ct) =>
            Failure is { } f && Failure is not IngestionException ? throw f : System.Text.Encoding.UTF8.GetBytes("png:" + Pages(pdf)[pageIndex]);

        private static string[] Pages(byte[] pdf) =>
            System.Text.Encoding.UTF8.GetString(pdf).Split('|', StringSplitOptions.RemoveEmptyEntries);
    }

    private sealed class FakeConverter(byte[]? pdf = null) : IDocumentConverter
    {
        public int Calls { get; private set; }

        public Task<byte[]> ConvertToPdfAsync(byte[] presentation, string extension, CancellationToken ct)
        {
            Calls++;
            return pdf is null ? throw new IngestionException(SofficeDocumentConverter.Unavailable) : Task.FromResult(pdf);
        }
    }

    private async Task<DeckRecord> DeckAsync(string type, byte[] content)
    {
        var deck = new DeckRecord(Guid.CreateVersion7(), Tenant, "", type);
        deck = deck with { SourceKey = DeckKeys.Source(Tenant, deck.Id, type) };
        await _objects.PutAsync(deck.SourceKey, new MemoryStream(content), "application/octet-stream", default);
        return deck;
    }

    private DeckRenderJob Job(IDeckStore store, ISlideRenderer? renderer = null, IDocumentConverter? converter = null,
        SlideLimits? limits = null)
    {
        var l = limits ?? new SlideLimits();
        return new DeckRenderJob(store, _objects, converter ?? new FakeConverter(), renderer ?? new FakeRenderer(),
            new SlideTextExtractor(l), l, NullLogger<DeckRenderJob>.Instance);
    }

    private async Task<string?> ReadAsync(string key)
    {
        var stream = await _objects.GetAsync(key, default);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task Pdf_deck_renders_every_page_to_the_object_store_and_marks_ready()
    {
        var deck = await DeckAsync("pdf", "one|two|three"u8.ToArray());
        var store = new FakeDeckStore(deck);

        await Job(store).RunAsync(Tenant, deck.Id, default);

        Assert.Equal("ready", store.Status);
        Assert.Equal([0, 1, 2], store.Slides.Select(s => s.SlideIndex));
        Assert.Equal(DeckKeys.Slide(Tenant, deck.Id, 2), store.Slides[2].ImageKey);
        Assert.Equal("png:three", await ReadAsync(store.Slides[2].ImageKey));
        // Not a real PDF, so text extraction falls back to empty text; the images still render.
        Assert.All(store.Slides, s => Assert.Equal(SlideText.Empty, s.Text));
    }

    [Fact]
    public async Task Pptx_deck_is_converted_and_keeps_its_speaker_notes()
    {
        var pptx = DeckSamples.Pptx(new DeckSamples.SlideSpec("Intro", "Hello", "Say hello."), new DeckSamples.SlideSpec("Demo", "Live"));
        var deck = await DeckAsync("pptx", pptx);
        var converter = new FakeConverter("a|b"u8.ToArray());
        var store = new FakeDeckStore(deck);

        await Job(store, converter: converter).RunAsync(Tenant, deck.Id, default);

        Assert.Equal(1, converter.Calls);
        Assert.Equal("ready", store.Status);
        Assert.Equal("Say hello.", store.Slides[0].Text.Notes);
        Assert.Equal("Demo", store.Slides[1].Text.Title);
    }

    [Fact]
    public async Task Pptx_text_that_does_not_line_up_with_the_pdf_falls_back_to_pdf_text()
    {
        var deck = await DeckAsync("pptx", DeckSamples.Pptx(new DeckSamples.SlideSpec("Only", "one")));
        var store = new FakeDeckStore(deck);

        await Job(store, converter: new FakeConverter("a|b"u8.ToArray())).RunAsync(Tenant, deck.Id, default);

        Assert.Equal(2, store.Slides.Count);
        Assert.All(store.Slides, s => Assert.Equal(string.Empty, s.Text.Notes));
    }

    [Fact]
    public async Task Pptx_without_a_converter_fails_with_the_pdf_hint()
    {
        var deck = await DeckAsync("pptx", DeckSamples.Pptx(new DeckSamples.SlideSpec("A", "b")));
        var store = new FakeDeckStore(deck);

        await Job(store).RunAsync(Tenant, deck.Id, default);

        Assert.Equal("error", store.Status);
        Assert.Equal(SofficeDocumentConverter.Unavailable, store.LastError);
    }

    [Theory]
    [InlineData("", "The deck has no slides.")]
    [InlineData("a|b|c", "The deck has more than 2 slides.")]
    public async Task Empty_or_oversized_decks_fail(string pages, string error)
    {
        var deck = await DeckAsync("pdf", System.Text.Encoding.UTF8.GetBytes(pages));
        var store = new FakeDeckStore(deck);

        await Job(store, limits: new SlideLimits { MaxSlides = 2 }).RunAsync(Tenant, deck.Id, default);

        Assert.Equal(error, store.LastError);
    }

    [Fact]
    public async Task Renderer_errors_and_unexpected_exceptions_are_stored_safely()
    {
        var deck = await DeckAsync("pdf", "a"u8.ToArray());
        var store = new FakeDeckStore(deck);
        await Job(store, new FakeRenderer { Failure = new IngestionException("Slide 1 could not be rendered.") }).RunAsync(Tenant, deck.Id, default);
        Assert.Equal("Slide 1 could not be rendered.", store.LastError);

        var other = await DeckAsync("pdf", "a"u8.ToArray());
        var store2 = new FakeDeckStore(other);
        await Job(store2, new FakeRenderer { Failure = new InvalidOperationException("secret detail") }).RunAsync(Tenant, other.Id, default);
        Assert.Equal("Rendering failed unexpectedly; try again.", store2.LastError);
    }

    [Fact]
    public async Task Missing_upload_and_timeout_fail_with_a_message()
    {
        var deck = new DeckRecord(Guid.CreateVersion7(), Tenant, "tenant/x/decks/missing.pdf", "pdf");
        var store = new FakeDeckStore(deck);
        await Job(store).RunAsync(Tenant, deck.Id, default);
        Assert.Equal("The uploaded deck is missing; upload it again.", store.LastError);

        var slow = await DeckAsync("pdf", "a"u8.ToArray());
        var store2 = new FakeDeckStore(slow);
        await Job(store2, limits: new SlideLimits { JobTimeout = TimeSpan.Zero }).RunAsync(Tenant, slow.Id, default);
        Assert.Equal("Rendering took longer than 0 minutes.", store2.LastError);
    }

    [Fact]
    public async Task Rerender_with_fewer_slides_deletes_the_surplus_images()
    {
        var deck = await DeckAsync("pdf", "a"u8.ToArray());
        var stale = DeckKeys.Slide(Tenant, deck.Id, 3);
        await _objects.PutAsync(stale, new MemoryStream([1]), "image/png", default);

        await Job(new FakeDeckStore(deck, previousCount: 4)).RunAsync(Tenant, deck.Id, default);

        Assert.Null(await ReadAsync(stale));
        Assert.Equal("png:a", await ReadAsync(DeckKeys.Slide(Tenant, deck.Id, 0)));
    }

    [Fact]
    public async Task Deck_deleted_while_rendering_leaves_no_images()
    {
        var deck = await DeckAsync("pdf", "a|b"u8.ToArray());
        var store = new FakeDeckStore(deck) { Deleted = true };

        await Job(store).RunAsync(Tenant, deck.Id, default);

        Assert.Null(await ReadAsync(DeckKeys.Slide(Tenant, deck.Id, 0)));
        Assert.Null(await ReadAsync(DeckKeys.Slide(Tenant, deck.Id, 1)));
    }

    [Fact]
    public async Task Handler_skips_unclaimable_decks_and_rejects_messages_without_ids()
    {
        var store = new FakeDeckStore(null);
        var handler = new RenderDeckHandler(Job(store));
        await handler.HandleAsync(Message(Tenant, Guid.CreateVersion7()), default);
        Assert.Equal("missing", store.Status);

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(Message(Guid.Empty, Guid.CreateVersion7()), default));
        await Assert.ThrowsAsync<ArgumentNullException>(() => handler.HandleAsync(null!, default));
    }

    private static RenderDeck Message(Guid tenant, Guid deck) =>
        new(correlationId: deck, deckId: deck, messageId: Guid.CreateVersion7(), schemaVersion: 1, sentAt: DateTimeOffset.UtcNow,
            tenantId: tenant);
}
