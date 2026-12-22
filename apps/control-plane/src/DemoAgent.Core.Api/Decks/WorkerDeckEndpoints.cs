using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Decks;

/// <summary>
/// Decks for the worker holding a worker JWT (ADR 0032): <c>GET /internal/v1/worker/decks</c> lists the ready decks of
/// its session's app plus tenant-wide decks; <c>GET /internal/v1/worker/decks/{id}</c> returns one with slide text,
/// notes and signed image URLs. Session and tenant come only from the token (hard rule 7); 409 once the session ended.
/// </summary>
internal static class WorkerDeckEndpoints
{
    public const string DecksPath = "/internal/v1/worker/decks";
    private static readonly string[] ActiveStatuses = ["requested", "assigned", "live", "ending"];

    public static void MapWorkerDeckEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(DecksPath, ListAsync).RequireAuthorization(WorkerAuth.Policy).ExcludeFromDescription();
        app.MapGet(DecksPath + "/{id:guid}", GetAsync).RequireAuthorization(WorkerAuth.Policy).ExcludeFromDescription();
    }

    private static async Task<WorkerDeckList> ListAsync(HttpContext http, TenantContext tenant, DemoAgentDb db,
        CancellationToken ct)
    {
        var appId = await SessionAppAsync(http, tenant, db, ct).ConfigureAwait(false);
        var decks = await db.Decks.AsNoTracking()
            .Where(d => d.Status == "ready" && (d.AppId == null || d.AppId == appId))
            .OrderBy(d => d.Title).Take(50)
            .Select(d => new WorkerDeckSummary(d.Id, d.Title, d.SlideCount)).ToListAsync(ct).ConfigureAwait(false);
        return new WorkerDeckList(decks);
    }

    private static async Task<WorkerDeck> GetAsync(Guid id, HttpContext http, TenantContext tenant, DemoAgentDb db,
        SlideUrlSigner signer, CancellationToken ct)
    {
        var appId = await SessionAppAsync(http, tenant, db, ct).ConfigureAwait(false);
        var deck = await db.Decks.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == id && d.Status == "ready" && (d.AppId == null || d.AppId == appId), ct)
            .ConfigureAwait(false) ?? throw ApiException.NotFound("Deck");
        var slides = await DeckViews.SlidesAsync(db, signer, deck, ct).ConfigureAwait(false);
        return new WorkerDeck(deck.Id, deck.Title, deck.SlideCount, slides);
    }

    private static async Task<Guid> SessionAppAsync(HttpContext http, TenantContext tenant, DemoAgentDb db, CancellationToken ct)
    {
        (Guid sessionId, Guid tenantId) = WorkerAuth.Claims(http.User)
            ?? throw new ApiException(ErrorCodes.Unauthorized, 401, "Unauthorized", "The worker token names no session.");
        tenant.Set(tenantId);
        var session = await db.Sessions.AsNoTracking().Where(s => s.Id == sessionId)
            .Select(s => new { s.AppId, s.Status }).SingleOrDefaultAsync(ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Session");
        return ActiveStatuses.Contains(session.Status) ? session.AppId : throw ApiException.Conflict("The session has ended.");
    }
}
