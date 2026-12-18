using DemoAgent.Core.Api.Data;
using DemoAgent.Shared.Storage;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace DemoAgent.Core.Api.Decks;

/// <summary>
/// <c>GET /v1/slides/{token}</c>: one slide PNG for the stage page's <c>&lt;img&gt;</c> (anonymous behind the Gateway; the
/// signed token is the grant, ADR 0032). Every failure is a bare 404 so a probe learns nothing.
/// </summary>
internal static class SlideImageEndpoint
{
    public static RouteGroupBuilder MapSlideImages(this RouteGroupBuilder v1)
    {
        v1.MapGet("/slides/{token}", GetAsync).WithTags("Decks").AllowAnonymous().ExcludeFromDescription();
        return v1;
    }

    private static async Task<IResult> GetAsync(string token, HttpContext http, SlideUrlSigner signer, TenantContext tenant,
        DemoAgentDb db, IObjectStore objects, CancellationToken ct)
    {
        if (signer.Verify(token) is not { } grant || (tenant.TenantId is { } current && current != grant.TenantId))
        {
            return Results.NotFound();
        }

        tenant.Set(grant.TenantId);
        var key = await db.DeckSlides.AsNoTracking()
            .Where(s => s.DeckId == grant.DeckId && s.SlideIndex == grant.SlideIndex)
            .Select(s => s.ImageKey).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var image = key is null ? null : await objects.GetAsync(key, ct).ConfigureAwait(false);
        if (image is null)
        {
            return Results.NotFound();
        }

        http.Response.Headers[HeaderNames.CacheControl] = "private, max-age=3600";
        http.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        return Results.Stream(image, "image/png");
    }
}
