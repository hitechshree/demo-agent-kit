using System.Text.RegularExpressions;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Jobs;
using DemoAgent.Core.Api.Maps;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Tenancy;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

/// <summary>
/// The explore worker's side of a job (ADR 0043), job token only (<c>scope=explore</c>; job and tenant come only from
/// the token, hard rule 7; the Gateway does not route <c>/internal</c>):
/// <list type="bullet">
/// <item><c>GET /internal/v1/worker/explore-job</c>: the job spec (app, forbidden rules, published map, limits).</item>
/// <item><c>POST .../updates</c>: an <see cref="ExploreJobUpdate"/> applied by <see cref="JobProgressRecorder"/>
/// (204; 409 for a transition that is not allowed, e.g. after the job ended).</item>
/// <item><c>POST .../draft</c>: the draft map (import format) becomes the app's next draft map version, once per job.
/// Screenshot refs are kept only under the job's own object-store prefix.</item>
/// </list>
/// </summary>
internal static partial class ExploreWorkerEndpoints
{
    public const string JobPath = "/internal/v1/worker/explore-job";
    public const long MaxUpdateBytes = JobProgressRecorder.MaxResultBytes + (64 * 1024);

    public static void MapExploreWorkerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(JobPath, GetJobAsync).RequireAuthorization(WorkerAuth.ExplorePolicy).ExcludeFromDescription();
        app.MapPost(JobPath + "/updates", UpdateAsync).RequireAuthorization(WorkerAuth.ExplorePolicy).ExcludeFromDescription()
            .AddEndpointFilter(async (ctx, next) =>
            {
                if (ctx.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                {
                    size.MaxRequestBodySize = MaxUpdateBytes;
                }

                return await next(ctx).ConfigureAwait(false);
            });
        app.MapPost(JobPath + "/draft", DraftAsync).RequireAuthorization(WorkerAuth.ExplorePolicy).ExcludeFromDescription();
    }

    /// <summary>Object keys an explore job may reference: <c>tenants/&lt;tenant&gt;/explore/&lt;job&gt;/screens/&lt;name&gt;.jpg</c>.</summary>
    public static string ScreenPrefix(Guid tenantId, Guid jobId) => $"tenants/{tenantId}/explore/{jobId}/screens/";

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}\\.jpg$")]
    private static partial Regex ScreenName();

    public static bool IsOwnScreen(string? key, Guid tenantId, Guid jobId)
    {
        var prefix = ScreenPrefix(tenantId, jobId);
        return key is not null && key.StartsWith(prefix, StringComparison.Ordinal) && ScreenName().IsMatch(key[prefix.Length..]);
    }

    private static async Task<(Job Job, Guid Tenant)> JobOfTokenAsync(HttpContext http, TenantContext tenant, DemoAgentDb db,
        CancellationToken ct)
    {
        (Guid jobId, Guid tenantId) = WorkerAuth.JobClaims(http.User)
            ?? throw new ApiException(ErrorCodes.Unauthorized, 401, "Unauthorized", "The job token names no job.");
        tenant.Set(tenantId);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Job");
        return (job, tenantId);
    }

    private static async Task<ExploreJobSpec> GetJobAsync(HttpContext http, TenantContext tenant, DemoAgentDb db, CancellationToken ct)
    {
        var (job, tenantId) = await JobOfTokenAsync(http, tenant, db, ct).ConfigureAwait(false);
        if (!JobStatuses.Active.Contains(job.Status))
        {
            throw ApiException.Conflict("The job has ended.");
        }

        var app = await db.TargetApps.AsNoTracking().SingleOrDefaultAsync(a => a.Id == job.AppId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("TargetApps");
        var published = await db.ProductMaps.AsNoTracking().Where(m => m.AppId == app.Id && m.Status == "published")
            .OrderByDescending(m => m.Version).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        var rules = await db.ForbiddenRules.AsNoTracking().Where(r => r.AppId == app.Id).OrderBy(r => r.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        MapImportDocument? map = null;
        LoginHints login;
        if (published is not null)
        {
            var publishedKeys = (await db.Playbooks.AsNoTracking().Where(p => p.AppId == app.Id && p.Status == "published")
                .ToListAsync(ct).ConfigureAwait(false)).Select(MapExporter.ExportKeyOf).ToHashSet(StringComparer.Ordinal);
            var full = await MapExporter.BuildAsync(db, app, published, ct).ConfigureAwait(false);
            map = full with { Playbooks = [.. full.Playbooks.Where(p => publishedKeys.Contains(p.Key))], ForbiddenRules = [] };
            login = LoginHints.Of(published, app);
        }
        else
        {
            var latest = await db.ProductMaps.AsNoTracking().Where(m => m.AppId == app.Id).OrderByDescending(m => m.Version)
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            login = latest is null ? LoginHints.OfApp(app) : LoginHints.Of(latest, app);
        }

        return new ExploreJobSpec(job.Id, tenantId, app.Id, job.Kind,
            new ExploreAppSpec(app.Name, app.BaseUrl, app.UrlAllowlist, login.LoginUrlGlobs, login.HomeMarker, app.ViewportWidth,
                app.ViewportHeight),
            app.CredentialRef,
            [.. rules.Select(r => new ExploreRuleSpec(r.Kind, Json.El(r.Pattern), r.Enabled))],
            map, ExploreJobSpec.DefaultMaxPages, ExploreJobSpec.DefaultMaxMinutes);
    }

    private static async Task<IResult> UpdateAsync(ExploreJobUpdate? update, HttpContext http, TenantContext tenant, DemoAgentDb db,
        JobProgressRecorder recorder, CancellationToken ct)
    {
        var (job, _) = await JobOfTokenAsync(http, tenant, db, ct).ConfigureAwait(false);
        if (update is null || update.JobId != job.Id)
        {
            throw ApiException.Validation("job_id", "The update is for another job.");
        }

        var progress = update.Progress is { } p
            ? new JobProgress(p.PagesVisited, p.PatternsFound, p.PagesQueued, p.EtaSeconds, p.PagesPerHour, p.MaxPages)
            : null;
        var status = update.Status switch
        {
            ExploreJobUpdateStatus.Running => JobStatuses.Running,
            ExploreJobUpdateStatus.Succeeded => JobStatuses.Succeeded,
            _ => JobStatuses.Failed,
        };
        var applied = await recorder.RecordAsync(job.Id, new JobUpdate(status, progress, update.Result, update.Error, update.DraftMapId), ct)
            .ConfigureAwait(false);
        return applied ? Results.NoContent() : throw ApiException.Conflict("The job does not take this update (it has ended).");
    }

    private static async Task<IResult> DraftAsync(HttpContext http, TenantContext tenant, DemoAgentDb db, CancellationToken ct)
    {
        var (job, tenantId) = await JobOfTokenAsync(http, tenant, db, ct).ConfigureAwait(false);
        if (job.Kind != JobStatuses.KindExplore || job.Status != JobStatuses.Running)
        {
            throw ApiException.Conflict("Only a running explore job can add a draft map.");
        }

        if (job.DraftMapId is not null)
        {
            throw ApiException.Conflict("This job already added its draft map.");
        }

        var app = await db.TargetApps.AsNoTracking().SingleOrDefaultAsync(a => a.Id == job.AppId, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("TargetApps");
        var parsed = MapImporter.Parse(await MapImportEndpoints.ReadBodyAsync(http.Request, ct).ConfigureAwait(false), app.BaseUrl);
        var doc = parsed with
        {
            // The explorer proposes no rules and its screenshots live under the job's own prefix; anything else is dropped.
            ForbiddenRules = [],
            Pages = [.. parsed.Pages.Select(p => IsOwnScreen(p.ScreenshotRef, tenantId, job.Id) ? p : p with { ScreenshotRef = null })],
        };
        var importer = new MapImporter(db);
        var strategy = db.Database.CreateExecutionStrategy();
        var map = await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                var (created, _) = await importer.ApplyAsync(app, doc,
                    new MapImportOptions(MayAddForbiddenRules: false, Audit: true), ct).ConfigureAwait(false);
                var tracked = await db.Jobs.SingleAsync(j => j.Id == job.Id, ct).ConfigureAwait(false);
                db.Entry(tracked).Property(j => j.DraftMapId).CurrentValue = created.Id;
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return created;
            }
        }).ConfigureAwait(false);
        return Results.Created($"/v1/apps/{app.Id}/maps/{map.Version}", new ExploreDraftCreated(map.Id, map.Version));
    }
}
