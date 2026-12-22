using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>
/// GET /v1/apps/{id}/onboarding (viewer+): the onboarding checklist and time-to-live tracker of the admin console
/// wizard, derived from existing data only (ADR 0033). RLS scopes every query to the caller's tenant.
/// </summary>
internal static class OnboardingEndpoints
{
    public static RouteGroupBuilder MapOnboarding(this RouteGroupBuilder v1)
    {
        v1.MapGet("/apps/{id:guid}/onboarding", GetAsync).WithTags("Target apps").RequireAuthorization(Roles.Viewer);
        return v1;
    }

    private static async Task<IResult> GetAsync(Guid id, DemoAgentDb db, ITenantContext tenant, ISecretStore secrets,
        TimeProvider clock, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        var app = await AppEndpoints.FindAppAsync(db, id, ct).ConfigureAwait(false);
        var hasCredentials = await secrets.GetAsync(app.CredentialRef, ct).ConfigureAwait(false) is not null;
        var credentialsSetAt = await db.AuditLog.AsNoTracking()
            .Where(a => a.EntityId == id && a.Action == "app.credentials.set")
            .MinAsync(a => (DateTimeOffset?)a.At, ct).ConfigureAwait(false);
        var firstPublishedAt = await db.ProductMaps.AsNoTracking().Where(m => m.AppId == id && m.PublishedAt != null)
            .MinAsync(m => m.PublishedAt, ct).ConfigureAwait(false);
        var personaCount = await db.Personas.AsNoTracking().CountAsync(ct).ConfigureAwait(false);
        var firstPersonaAt = await db.Personas.AsNoTracking().MinAsync(p => (DateTimeOffset?)p.CreatedAt, ct).ConfigureAwait(false);
        var sources = db.KnowledgeSources.AsNoTracking().Where(s => s.AppId == id || s.AppId == null);
        var sourceCount = await sources.CountAsync(ct).ConfigureAwait(false);
        var ready = sources.Where(s => s.Status == "ready");
        var readyCount = await ready.CountAsync(ct).ConfigureAwait(false);
        var firstReadyAt = await ready.MinAsync(s => s.LastIngestedAt, ct).ConfigureAwait(false);
        var origins = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.AllowedWidgetOrigins)
            .SingleAsync(ct).ConfigureAwait(false);
        var firstWidgetAt = await db.Sessions.AsNoTracking().Where(s => s.AppId == id && s.Channel == "widget")
            .MinAsync(s => (DateTimeOffset?)s.RequestedAt, ct).ConfigureAwait(false);

        var facts = new OnboardingFacts(id, app.CreatedAt, app.LoginMethod, hasCredentials, credentialsSetAt,
            firstPublishedAt, firstPersonaAt, personaCount, readyCount, sourceCount, firstReadyAt,
            origins.Length, firstWidgetAt);
        return Results.Ok(OnboardingBuilder.Build(facts, clock.GetUtcNow()));
    }
}
