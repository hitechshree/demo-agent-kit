using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Knowledge;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Tenancy;
using FluentValidation;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record KnowledgeSearchRequest(string Query, int? TopK, Guid? AppId);

internal sealed record KnowledgeSearchResponse(IReadOnlyList<KnowledgeSearchHit> Results);

internal sealed class KnowledgeSearchRequestValidator : AbstractValidator<KnowledgeSearchRequest>
{
    public const int MaxTopK = 8;

    public KnowledgeSearchRequestValidator()
    {
        RuleFor(r => r.Query).NotEmpty().MaximumLength(500).Must(q => !string.IsNullOrWhiteSpace(q))
            .WithMessage("query must not be blank.");
        RuleFor(r => r.TopK).InclusiveBetween(1, MaxTopK);
    }
}

/// <summary>
/// <c>POST /v1/knowledge/search</c> (03-api.md 4.3) for the admin test console (viewer and up, any app of the tenant,
/// or every source without <c>app_id</c>) and for workers (worker JWT: the tenant and the app come from the token's
/// session, which must still be open). The tenant never comes from the body (hard rule 7).
/// </summary>
internal static class KnowledgeSearchEndpoint
{
    public const string Path = "/knowledge/search";
    private const int DefaultTopK = 5;
    private static readonly string[] OpenStatuses = ["requested", "assigned", "live", "ending"];

    public static void MapKnowledgeSearch(this RouteGroupBuilder v1) =>
        v1.MapPost(Path, SearchAsync).WithTags("Knowledge").RequireAuthorization(KnowledgeSearchAuth.Policy)
            .AddEndpointFilter<ValidationFilter<KnowledgeSearchRequest>>();

    private static async Task<KnowledgeSearchResponse> SearchAsync(KnowledgeSearchRequest body, HttpContext http,
        TenantContext tenant, DemoAgentDb db, KnowledgeSearch search, CancellationToken ct)
    {
        var appId = await ScopeAsync(body, http, tenant, db, ct).ConfigureAwait(false);
        var hits = await search.SearchAsync(body.Query.Trim(), body.TopK ?? DefaultTopK, appId, ct).ConfigureAwait(false);
        return new KnowledgeSearchResponse(hits);
    }

    /// <summary>The app to search, after checking who calls: a worker (its session's app) or an admin.</summary>
    private static async Task<Guid?> ScopeAsync(KnowledgeSearchRequest body, HttpContext http, TenantContext tenant,
        DemoAgentDb db, CancellationToken ct)
    {
        if (await WorkerAsync(http).ConfigureAwait(false) is { } worker)
        {
            tenant.Set(worker.Tenant);
            var session = await db.Sessions.AsNoTracking().Where(s => s.Id == worker.Session)
                .Select(s => new { s.AppId, s.Status }).SingleOrDefaultAsync(ct).ConfigureAwait(false)
                ?? throw ApiException.NotFound("Session");
            if (!OpenStatuses.Contains(session.Status))
            {
                throw ApiException.Conflict("The session has ended.");
            }

            if (body.AppId is { } requested && requested != session.AppId)
            {
                throw ApiException.Forbidden("A worker can only search its session's app.");
            }

            return session.AppId;
        }

        if (!Roles.AtLeast(Roles.Viewer).Any(http.User.IsInRole) || tenant.TenantId is null)
        {
            throw ApiException.Forbidden("A viewer role or a worker token is required.");
        }

        if (body.AppId is { } appId && !await db.TargetApps.AnyAsync(a => a.Id == appId, ct).ConfigureAwait(false))
        {
            throw ApiException.Validation("app_id", "Unknown app.");
        }

        return body.AppId;
    }

    /// <summary>The caller's session and tenant when the request carries a valid worker JWT (checked by its own scheme).</summary>
    private static async Task<(Guid Session, Guid Tenant)?> WorkerAsync(HttpContext http)
    {
        if (!KnowledgeSearchAuth.WorkerSchemeRegistered(http.RequestServices))
        {
            return null;
        }

        var result = await http.AuthenticateAsync(WorkerAuth.Scheme).ConfigureAwait(false);
        return result.Succeeded && result.Principal.HasClaim(Shared.Auth.WorkerTokens.ScopeClaim, Shared.Auth.WorkerTokens.Scope)
            ? WorkerAuth.Claims(result.Principal)
            : null;
    }
}
