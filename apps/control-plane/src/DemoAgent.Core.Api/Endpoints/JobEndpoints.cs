using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Jobs;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Endpoints;

internal sealed record ExploreStarted(Guid JobId);

internal sealed record JobResponse(
    Guid Id, Guid AppId, string Kind, string Status, string Trigger, JsonElement Progress, JsonElement? Result,
    string? Error, Guid? DraftMapId, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// <c>POST /v1/apps/{id}/explore</c> (admin+: it drives a browser through the tenant's app) and <c>GET /v1/jobs/{id}</c>
/// (viewer+) with progress: pages visited, patterns found, ETA (03-api.md section 4.2, task 3.1, ADR 0031).
/// </summary>
internal static class JobEndpoints
{
    public static void MapJobs(this RouteGroupBuilder v1)
    {
        v1.MapPost("/apps/{id:guid}/explore", StartExploreAsync).RequireAuthorization(Roles.Admin).WithTags("Target apps");
        v1.MapGet("/jobs/{id:guid}", GetAsync).RequireAuthorization(Roles.Viewer).WithTags("Jobs");
    }

    private static async Task<IResult> StartExploreAsync(Guid id, HttpContext http, DemoAgentDb db, ITenantContext tenant,
        IExploreDispatcher dispatcher, TimeProvider clock, CancellationToken ct)
    {
        var tenantId = tenant.Require();
        var app = await AppEndpoints.FindAppAsync(db, id, ct).ConfigureAwait(false);
        if (app.Status == "disabled")
        {
            throw ApiException.Conflict("The app is disabled.");
        }

        if (await db.Jobs.AnyAsync(j => j.AppId == id && j.Kind == JobStatuses.KindExplore
                && JobStatuses.Active.Contains(j.Status), ct).ConfigureAwait(false))
        {
            throw ApiException.Conflict("An explore job for this app is already queued or running.");
        }

        var now = clock.GetUtcNow();
        var job = new Job
        {
            Id = Guid.CreateVersion7(), TenantId = tenantId, AppId = id, Kind = JobStatuses.KindExplore,
            CreatedBy = await http.CurrentUserIdAsync(db, ct).ConfigureAwait(false), CreatedAt = now, UpdatedAt = now,
        };
        db.Jobs.Add(job);
        await http.AuditAsync(db, tenantId, "job.explore", "target_app", id, null, new { JobId = job.Id }, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false); // the partial unique index answers 409 on a race
        await dispatcher.DispatchAsync(job, ct).ConfigureAwait(false);
        return Results.Accepted($"/v1/jobs/{job.Id}", new ExploreStarted(job.Id));
    }

    private static async Task<IResult> GetAsync(Guid id, DemoAgentDb db, TestJobs tests, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct).ConfigureAwait(false)
            ?? throw ApiException.NotFound("Job");
        if (TestJobs.IsTestKind(job.Kind) && JobStatuses.Active.Contains(job.Status)
            && await tests.ExpireStaleAsync(job.AppId, ct).ConfigureAwait(false) > 0)
        {
            job = await db.Jobs.AsNoTracking().FirstAsync(j => j.Id == id, ct).ConfigureAwait(false);
        }

        return Results.Ok(new JobResponse(job.Id, job.AppId, job.Kind, job.Status, job.Trigger, Json.El(job.Progress),
            job.Result is null ? null : Json.El(job.Result), job.Error, job.DraftMapId, job.CreatedAt, job.StartedAt,
            job.FinishedAt, job.UpdatedAt));
    }
}
