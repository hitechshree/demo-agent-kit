using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Decks;

/// <summary>Entity to response mapping shared by the admin and worker deck endpoints (ADR 0032).</summary>
internal static class DeckViews
{
    public static DeckResponse ToResponse(Deck d) => new(
        d.Id, d.AppId, d.Title, d.SourceType, d.Status, d.SlideCount, d.LastError, d.CreatedAt, d.RenderedAt);

    public static async Task<IReadOnlyList<SlideResponse>> SlidesAsync(DemoAgentDb db, SlideUrlSigner signer, Deck deck,
        CancellationToken ct)
    {
        var slides = await db.DeckSlides.AsNoTracking().Where(s => s.DeckId == deck.Id).OrderBy(s => s.SlideIndex)
            .ToListAsync(ct).ConfigureAwait(false);
        return slides.Select(s => ToResponse(s, signer)).ToList();
    }

    private static SlideResponse ToResponse(DeckSlide s, SlideUrlSigner signer) =>
        new(s.SlideIndex, s.Title, s.Text, s.Notes, signer.Url(s.TenantId, s.DeckId, s.SlideIndex));
}
