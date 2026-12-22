using System.Text.Json;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Maps;
using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Http;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Login checks and playbook tests as short worker jobs (ADR 0041). A <c>core.jobs</c> row (kind <c>test_login</c> or
/// <c>test_playbook</c>) is created, handed to a ready worker through the Orchestrator and set <c>running</c>; the worker
/// reports the result to <c>POST /internal/v1/worker/jobs/result</c>; the caller polls <c>GET /v1/jobs/{id}</c>. With no
/// Orchestrator, no ready worker or no broker the call answers 503 <c>no_capacity</c> and the row (if any) is failed. A
/// job without a result after <see cref="Timeout"/> is failed when next read, so it never blocks the next test.
/// </summary>
internal sealed class TestJobs(DemoAgentDb db, ITestJobDispatcher dispatcher, TimeProvider clock)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);
    public const string TimeoutError = "No worker reported a result in time.";
    public const string NoWorkerError = "No worker was available.";
    private static readonly string[] Kinds = [JobStatuses.KindTestLogin, JobStatuses.KindTestPlaybook];
    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static bool IsTestKind(string kind) => Kinds.Contains(kind);

    public Task<TestJobStarted> TestLoginAsync(TargetApp app, Guid? createdBy, CancellationToken ct) =>
        StartAsync(app, JobStatuses.KindTestLogin, null, createdBy, ct);

    public async Task<TestJobStarted> TestPlaybookAsync(Playbook playbook, Guid? createdBy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(playbook);
        var app = await db.TargetApps.AsNoTracking().SingleAsync(a => a.Id == playbook.AppId, ct).ConfigureAwait(false);
        return await StartAsync(app, JobStatuses.KindTestPlaybook, playbook, createdBy, ct).ConfigureAwait(false);
    }

    /// <summary>Fails active test jobs of the app older than <see cref="Timeout"/>; returns how many.</summary>
    public Task<int> ExpireStaleAsync(Guid appId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var cutoff = now - Timeout;
        return db.Jobs.Where(j => j.AppId == appId && Kinds.Contains(j.Kind) && JobStatuses.Active.Contains(j.Status)
                && j.CreatedAt < cutoff)
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, JobStatuses.Failed).SetProperty(j => j.Error, TimeoutError)
                .SetProperty(j => j.FinishedAt, now).SetProperty(j => j.UpdatedAt, now), ct);
    }

    private async Task<TestJobStarted> StartAsync(TargetApp app, string kind, Playbook? playbook, Guid? createdBy, CancellationToken ct)
    {
        var what = kind == JobStatuses.KindTestLogin ? "Login testing" : "Playbook testing";
        if (!dispatcher.Available)
        {
            throw NoCapacity($"{what} needs the Orchestrator and a ready worker; ORCHESTRATOR_URL is not configured.");
        }

        if (app.Status == "disabled")
        {
            throw ApiException.Conflict("The app is disabled.");
        }

        await ExpireStaleAsync(app.Id, ct).ConfigureAwait(false);
        if (await db.Jobs.AnyAsync(j => j.AppId == app.Id && j.Kind == kind && JobStatuses.Active.Contains(j.Status), ct)
                .ConfigureAwait(false))
        {
            throw ApiException.Conflict($"A {kind} job for this app is already queued or running.");
        }

        var spec = await SpecAsync(app, playbook, ct).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var progress = playbook is null ? "{}" : JsonSerializer.Serialize(new { PlaybookId = playbook.Id }, Snake);
        var job = new Job
        {
            Id = Guid.CreateVersion7(), TenantId = app.TenantId, AppId = app.Id, Kind = kind, CreatedBy = createdBy,
            Progress = JsonDocument.Parse(progress), CreatedAt = now, UpdatedAt = now,
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct).ConfigureAwait(false); // the partial unique index answers 409 on a race

        var region = await db.Tenants.Where(t => t.Id == app.TenantId).Select(t => t.Region).SingleAsync(ct).ConfigureAwait(false);
        var taken = await dispatcher.DispatchAsync(new TestJobRequest(job.Id, app.TenantId, app.Id, kind, region, spec), ct)
            .ConfigureAwait(false);
        var entry = db.Entry(job);
        entry.Property(j => j.Status).CurrentValue = taken ? JobStatuses.Running : JobStatuses.Failed;
        entry.Property(j => j.UpdatedAt).CurrentValue = clock.GetUtcNow();
        if (taken)
        {
            entry.Property(j => j.StartedAt).CurrentValue = clock.GetUtcNow();
        }
        else
        {
            entry.Property(j => j.Error).CurrentValue = NoWorkerError;
            entry.Property(j => j.FinishedAt).CurrentValue = clock.GetUtcNow();
        }

        await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        return taken
            ? new TestJobStarted(job.Id, kind, JobStatuses.Running)
            : throw NoCapacity($"{what}: no worker is ready, or the Orchestrator or message broker is unavailable. Retry shortly.");
    }

    /// <summary>
    /// The worker's job spec: app settings and login hints, the credential ref (never a credential, hard rule 4), the
    /// enabled forbidden rules and, for a playbook test, the playbook, both in the import format (ADR 0021).
    /// </summary>
    private async Task<JsonElement> SpecAsync(TargetApp app, Playbook? playbook, CancellationToken ct)
    {
        var map = await db.ProductMaps.AsNoTracking().FirstOrDefaultAsync(m => m.AppId == app.Id && m.Status == "published", ct)
            .ConfigureAwait(false);
        var hints = map is null ? LoginHints.OfApp(app) : LoginHints.Of(map, app);
        var rules = await db.ForbiddenRules.AsNoTracking().Where(r => r.AppId == app.Id && r.Enabled).OrderBy(r => r.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        var spec = new Dictionary<string, object?>
        {
            ["app"] = new Dictionary<string, object?>
            {
                ["name"] = app.Name, ["base_url"] = app.BaseUrl, ["url_allowlist"] = app.UrlAllowlist,
                ["login_url_globs"] = hints.LoginUrlGlobs, ["home_marker"] = hints.HomeMarker,
                ["viewport_width"] = app.ViewportWidth, ["viewport_height"] = app.ViewportHeight,
            },
            ["credential_ref"] = app.LoginMethod == "none" ? null : app.CredentialRef,
            ["forbidden_rules"] = rules.Select(r => new Dictionary<string, object?>
            {
                ["kind"] = r.Kind, ["pattern"] = Json.El(r.Pattern), ["enabled"] = true,
            }).ToList(),
            ["playbook"] = playbook is null ? null : new Dictionary<string, object?>
            {
                ["key"] = MapExporter.ExportKeyOf(playbook), ["intent"] = playbook.Intent, ["trigger_phrases"] = playbook.TriggerPhrases,
                ["steps"] = Json.El(playbook.Steps), ["success_check"] = Json.El(playbook.SuccessCheck),
                ["params_schema"] = Json.ElOrNull(playbook.ParamsSchema),
            },
        };
        return JsonSerializer.SerializeToElement(spec);
    }

    private static ApiException NoCapacity(string detail) =>
        new(ErrorCodes.NoCapacity, StatusCodes.Status503ServiceUnavailable, "No worker available", detail) { RetryAfterSeconds = 5 };
}
