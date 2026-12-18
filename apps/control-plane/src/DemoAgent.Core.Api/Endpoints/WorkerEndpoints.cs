using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Maps;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>
/// <c>GET /internal/v1/worker/session</c>: the session context for the worker holding a worker JWT (ADR 0015). The
/// session and tenant come only from the validated token (hard rule 7); the Gateway does not route <c>/internal</c>.
/// 409 when the session has already ended.
/// </summary>
internal static class WorkerEndpoints
{
    public const string SessionPath = "/internal/v1/worker/session";
    private static readonly string[] ActiveStatuses = ["requested", "assigned", "live", "ending"];

    public static void MapWorkerEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet(SessionPath, GetSessionAsync).RequireAuthorization(WorkerAuth.Policy).ExcludeFromDescription();

    private static async Task<WorkerSessionContext> GetSessionAsync(HttpContext http, TenantContext tenant, DemoAgentDb db,
        CancellationToken ct)
    {
        (Guid sessionId, Guid tenantId) = WorkerAuth.Claims(http.User)
            ?? throw new ApiException(ErrorCodes.Unauthorized, 401, "Unauthorized", "The worker token names no session.");
        tenant.Set(tenantId);
        var session = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.Id == sessionId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Session");
        if (!ActiveStatuses.Contains(session.Status))
        {
            throw ApiException.Conflict("The session has ended.");
        }

        var app = await db.TargetApps.AsNoTracking().SingleOrDefaultAsync(a => a.Id == session.AppId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("TargetApps");
        var persona = await db.Personas.AsNoTracking().SingleOrDefaultAsync(p => p.Id == session.PersonaId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Personas");
        var tenantRow = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tenantId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Tenants");
        var mapRow = await db.ProductMaps.AsNoTracking().SingleOrDefaultAsync(m => m.Id == session.MapVersionId, ct)
            .ConfigureAwait(false) ?? throw ApiException.NotFound("Map");
        var map = await MapAsync(db, mapRow, app.Id, ct).ConfigureAwait(false);
        var login = LoginHints.Of(mapRow, app);
        return new WorkerSessionContext(
            new WorkerSessionInfo(session.Id, session.Channel, session.Language, session.Status),
            new WorkerAppInfo(app.Id, app.Name, app.BaseUrl, app.UrlAllowlist, app.LoginMethod,
                login.LoginUrlGlobs, login.HomeMarker,
                app.ResetMethod, app.ResetHookUrl, app.ViewportWidth, app.ViewportHeight, app.ZoomPercent),
            map,
            new WorkerPersonaInfo(persona.Id, persona.Name, persona.DisplayTitle, persona.Languages, persona.DefaultLanguage,
                persona.Tone, persona.Greeting, persona.DisclosureText is null ? null : Json.El(persona.DisclosureText),
                persona.BookingLink, persona.MaxMinutes, Json.El(persona.QualificationFields), Json.El(persona.Voice),
                persona.BookingLink is { Length: > 0 } link ? new WorkerBookingInfo(persona.BookingProvider, link) : null,
                Decks.MeetingSlidesOption.From(persona.MeetingSlides)),
            new WorkerTenantInfo(tenantRow.Name, tenantRow.RecordingEnabled));
    }

    private static async Task<WorkerMapInfo> MapAsync(DemoAgentDb db, ProductMap map, Guid appId, CancellationToken ct)
    {
        var mapId = map.Id;
        var pages = await db.MapPages.AsNoTracking().Where(p => p.MapId == mapId).OrderBy(p => p.PageKey)
            .Select(p => new WorkerPageInfo(p.PageKey, p.UrlPattern, p.Title, p.Purpose)).ToListAsync(ct).ConfigureAwait(false);
        var features = await db.Features.AsNoTracking().Where(f => f.MapId == mapId).OrderByDescending(f => f.Priority)
            .ToListAsync(ct).ConfigureAwait(false);
        var rules = await db.ForbiddenRules.AsNoTracking().Where(r => r.AppId == appId && r.Enabled).OrderBy(r => r.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        var playbooks = await db.Playbooks.AsNoTracking().Where(p => p.AppId == appId && p.Status == "published")
            .OrderBy(p => p.Intent).ToListAsync(ct).ConfigureAwait(false);
        return new WorkerMapInfo(map.Id, map.Version, map.AppSummary, Json.El(map.SampleData), pages,
            [.. features.Select(f => new FeatureDto(f.Name, f.Description, f.TalkingPoints, f.PageKeys, f.Audiences, f.Priority))],
            [.. rules.Select(r => new WorkerRuleInfo(r.Id, r.Kind, Json.El(r.Pattern)))],
            [.. playbooks.Select(p => new WorkerPlaybookInfo(p.Id, p.Intent, p.TriggerPhrases, Json.El(p.Steps),
                Json.El(p.SuccessCheck), p.ParamsSchema is null ? null : Json.El(p.ParamsSchema), p.Version))]);
    }
}
