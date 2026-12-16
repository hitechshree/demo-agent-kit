using DemoAgent.Ingestion.Data;
using DemoAgent.Shared.Storage;

namespace DemoAgent.Ingestion.Slides;

/// <summary>
/// One deck render (task 2.4, ADR 0032): claim the deck, read the upload, convert PPTX to PDF, render every page to a
/// 1280x720 PNG in the object store, extract slide text and notes, then swap the slide rows and mark the deck
/// <c>ready</c> in one transaction. Expected failures mark it <c>error</c> with a safe message.
/// </summary>
internal sealed partial class DeckRenderJob(IDeckStore store, IObjectStore objects, IDocumentConverter converter,
    ISlideRenderer renderer, SlideTextExtractor extractor, SlideLimits limits, ILogger<DeckRenderJob> logger)
{
    public const string PngContentType = "image/png";

    public async Task RunAsync(Guid tenantId, Guid deckId, CancellationToken ct)
    {
        var deck = await store.ClaimAsync(tenantId, deckId, ct).ConfigureAwait(false);
        if (deck is null)
        {
            LogSkipped(deckId);
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limits.JobTimeout);
        string? error = null;
        try
        {
            await RenderAsync(deck, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            error = $"Rendering took longer than {limits.JobTimeout.TotalMinutes:0} minutes.";
        }
        catch (IngestionException ex)
        {
            error = ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogUnexpected(deckId, ex.GetType().Name, ex);
            error = "Rendering failed unexpectedly; try again.";
        }

        if (error is not null)
        {
            LogFailed(deckId, error);
            await store.FailAsync(tenantId, deckId, error, ct).ConfigureAwait(false);
        }
    }

    private async Task RenderAsync(DeckRecord deck, CancellationToken ct)
    {
        var source = await ReadAsync(deck.SourceKey, ct).ConfigureAwait(false);
        var isPptx = deck.SourceType == "pptx";
        var pdf = isPptx ? await converter.ConvertToPdfAsync(source, ".pptx", ct).ConfigureAwait(false) : source;
        var pages = renderer.PageCount(pdf);
        if (pages == 0)
        {
            throw new IngestionException("The deck has no slides.");
        }

        if (pages > limits.MaxSlides)
        {
            throw new IngestionException($"The deck has more than {limits.MaxSlides} slides.");
        }

        var texts = Texts(isPptx ? extractor.FromPptx(source, ct) : [], pdf, pages, ct);
        var slides = new List<NewSlide>(pages);
        for (var index = 0; index < pages; index++)
        {
            var png = renderer.RenderPng(pdf, index, ct);
            var key = DeckKeys.Slide(deck.TenantId, deck.Id, index);
            using var stream = new MemoryStream(png, writable: false);
            await objects.PutAsync(key, stream, PngContentType, ct).ConfigureAwait(false);
            slides.Add(new NewSlide(index, key, texts[index]));
        }

        var previous = await store.ReplaceSlidesAsync(deck.TenantId, deck.Id, slides, ct).ConfigureAwait(false);
        if (previous is null)
        {
            // Deleted while rendering: remove what this run wrote.
            await DeleteSlidesAsync(deck, 0, pages).ConfigureAwait(false);
            LogSkipped(deck.Id);
            return;
        }

        await DeleteSlidesAsync(deck, pages, previous.Value).ConfigureAwait(false);
        LogRendered(deck.Id, pages);
    }

    /// <summary>PPTX text when it lines up with the PDF pages (hidden slides are skipped by both), else the PDF text.</summary>
    private IReadOnlyList<SlideText> Texts(IReadOnlyList<SlideText> fromPptx, byte[] pdf, int pages, CancellationToken ct) =>
        fromPptx.Count == pages ? fromPptx : extractor.FromPdf(pdf, pages, ct);

    private async Task<byte[]> ReadAsync(string key, CancellationToken ct)
    {
        var stream = await objects.GetAsync(key, ct).ConfigureAwait(false)
            ?? throw new IngestionException("The uploaded deck is missing; upload it again.");
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            if (buffer.Length > limits.MaxPdfBytes)
            {
                throw new IngestionException("The deck is too large.");
            }

            return buffer.ToArray();
        }
    }

    private async Task DeleteSlidesAsync(DeckRecord deck, int from, int to)
    {
        for (var index = from; index < to; index++)
        {
            await objects.DeleteAsync(DeckKeys.Slide(deck.TenantId, deck.Id, index), CancellationToken.None).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deck {DeckId} is gone or already rendered; skipped")]
    private partial void LogSkipped(Guid deckId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deck {DeckId} rendered: {Slides} slides")]
    private partial void LogRendered(Guid deckId, int slides);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deck {DeckId} failed: {Error}")]
    private partial void LogFailed(Guid deckId, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Deck {DeckId}: unexpected {Error}")]
    private partial void LogUnexpected(Guid deckId, string error, Exception exception);
}
