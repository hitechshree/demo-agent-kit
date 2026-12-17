using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Storage;
using DemoAgent.Shared.Tenancy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Decks;

/// <summary>
/// <c>/v1/decks</c>: upload a PDF or PPTX deck, list, read (with signed slide URLs), re-render and delete (ADR 0032).
/// Reads: viewer; writes: editor. Rendering runs in the Ingestion service (queue <c>slides.render</c>).
/// </summary>
internal static class DeckEndpoints
{
    public const long MaxUploadBytes = 50L * 1024 * 1024;
    public const int MaxTitleChars = 300;

    private static readonly byte[] PdfMagic = "%PDF-"u8.ToArray();
    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04];

    public static RouteGroupBuilder MapDecks(this RouteGroupBuilder v1)
    {
        var group = v1.MapGroup("/decks").WithTags("Decks");
        group.MapGet("", ListAsync).RequireAuthorization(Roles.Viewer);
        group.MapGet("/{id:guid}", GetAsync).RequireAuthorization(Roles.Viewer);
        group.MapPost("", UploadAsync).RequireAuthorization(Roles.Editor).DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(MaxUploadBytes + (1024 * 1024)));
        group.MapPost("/{id:guid}/render", RenderAsync).RequireAuthorization(Roles.Editor);
        group.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization(Roles.Editor);
        return group;
    }

    private static async Task<IResult> ListAsync(DemoAgentDb db, CancellationToken ct)
    {
        var decks = await db.Decks.AsNoTracking().OrderByDescending(d => d.CreatedAt).ToListAsync(ct).ConfigureAwait(false);
        return Results.Ok(decks.Select(DeckViews.ToResponse));
    }

    private static async Task<IResult> GetAsync(Guid id, DemoAgentDb db, SlideUrlSigner signer, CancellationToken ct)
    {
        var deck = await FindAsync(db, id, ct).ConfigureAwait(false);
        var slides = await DeckViews.SlidesAsync(db, signer, deck, ct).ConfigureAwait(false);
        return Results.Ok(new DeckDetailResponse(DeckViews.ToResponse(deck), slides));
    }

    private static async Task<IResult> UploadAsync(IFormFile? file, [FromForm(Name = "title")] string? title,
        [FromForm(Name = "app_id")] Guid? appId, DemoAgentDb db, ITenantContext tenant, IObjectStore objects,
        IDeckRenderQueue queue, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        var (sourceType, contentType) = await CheckFileAsync(file, ct).ConfigureAwait(false);
        var deckTitle = (string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(file!.FileName) : title).Trim();
        if (deckTitle.Length is 0 or > MaxTitleChars)
        {
            throw ApiException.Validation("title", $"title must be 1 to {MaxTitleChars} characters.");
        }

        if (appId is { } app && !await db.TargetApps.AnyAsync(a => a.Id == app, ct).ConfigureAwait(false))
        {
            throw ApiException.Validation("app_id", "Unknown app.");
        }

        var id = Guid.CreateVersion7();
        var key = DeckKeys.Source(tenantId, id, sourceType);
        var stream = file!.OpenReadStream();
        await using (stream.ConfigureAwait(false))
        {
            await objects.PutAsync(key, stream, contentType, ct).ConfigureAwait(false);
        }

        var deck = new Deck { Id = id, TenantId = tenantId, AppId = appId, Title = deckTitle, SourceKey = key, SourceType = sourceType };
        db.Decks.Add(deck);
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await queue.EnqueueRenderAsync(tenantId, id, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Leave nothing behind for the client to retry over: no orphan row, no orphan file.
            if (db.Entry(deck).State == EntityState.Unchanged)
            {
                db.Decks.Remove(deck);
                await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await objects.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return Results.Created($"/v1/decks/{id}", DeckViews.ToResponse(deck));
    }

    private static async Task<IResult> RenderAsync(Guid id, DemoAgentDb db, IDeckRenderQueue queue, CancellationToken ct)
    {
        var deck = await FindAsync(db, id, ct).ConfigureAwait(false);
        var claimed = await db.Decks.Where(d => d.Id == id && d.Status != "rendering")
            .ExecuteUpdateAsync(d => d.SetProperty(x => x.Status, "pending").SetProperty(x => x.LastError, (string?)null), ct)
            .ConfigureAwait(false);
        if (claimed == 0)
        {
            throw ApiException.Conflict("The deck is already being rendered.");
        }

        try
        {
            await queue.EnqueueRenderAsync(deck.TenantId, id, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await db.Decks.Where(d => d.Id == id && d.Status == "pending")
                .ExecuteUpdateAsync(d => d.SetProperty(x => x.Status, deck.Status).SetProperty(x => x.LastError, deck.LastError),
                    CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return Results.Accepted($"/v1/decks/{id}", DeckViews.ToResponse(await FindAsync(db, id, ct).ConfigureAwait(false)));
    }

    private static async Task<IResult> DeleteAsync(Guid id, DemoAgentDb db, IObjectStore objects, CancellationToken ct)
    {
        var deck = await FindAsync(db, id, ct, tracked: true).ConfigureAwait(false);
        var imageKeys = await db.DeckSlides.AsNoTracking().Where(s => s.DeckId == id).Select(s => s.ImageKey)
            .ToListAsync(ct).ConfigureAwait(false);
        db.Decks.Remove(deck);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        foreach (var key in imageKeys.Append(deck.SourceKey))
        {
            await objects.DeleteAsync(key, CancellationToken.None).ConfigureAwait(false);
        }

        return Results.NoContent();
    }

    /// <summary>Extension and magic bytes must agree: PDF (<c>%PDF-</c>) or PPTX (a zip package).</summary>
    private static async Task<(string SourceType, string ContentType)> CheckFileAsync(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
        {
            throw ApiException.Validation("file", "A non-empty file is required.");
        }

        if (file.Length > MaxUploadBytes)
        {
            throw ApiException.Validation("file", "Decks are limited to 50 MB.");
        }

        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        var (sourceType, contentType, magic) = extension switch
        {
            ".pdf" => ("pdf", "application/pdf", PdfMagic),
            ".pptx" => ("pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation", ZipMagic),
            _ => throw ApiException.Validation("file", "Allowed types: pdf, pptx."),
        };
        var head = new byte[magic.Length];
        var stream = file.OpenReadStream();
        await using (stream.ConfigureAwait(false))
        {
            var read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
            if (read < head.Length || !head.AsSpan().SequenceEqual(magic))
            {
                throw ApiException.Validation("file", $"The file is not a valid {sourceType.ToUpperInvariant()}.");
            }
        }

        return (sourceType, contentType);
    }

    private static async Task<Deck> FindAsync(DemoAgentDb db, Guid id, CancellationToken ct, bool tracked = false)
    {
        var query = tracked ? db.Decks : db.Decks.AsNoTracking();
        return await query.FirstOrDefaultAsync(d => d.Id == id, ct).ConfigureAwait(false) ?? throw ApiException.NotFound("Deck");
    }
}
