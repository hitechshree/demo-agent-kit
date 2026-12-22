using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Jobs;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Shared.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>ADR 0043: the explore worker's job routes (job token), the job recorder, alerts and the dispatch sweep.</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ExploreWorkerApiTests(ApiFixture api)
{
    private const string JobPath = "/internal/v1/worker/explore-job";

    private static string JobToken(Guid job, Guid tenant, string scope = WorkerTokens.ExploreScope, string key = ApiFixture.WorkerKey) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = WorkerTokens.Issuer,
            Audience = WorkerTokens.Audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "x-test", ["job_id"] = job.ToString(), ["tenant_id"] = tenant.ToString(), ["scope"] = scope,
            },
            SigningCredentials = new SigningCredentials(WorkerTokens.SigningKey(key), SecurityAlgorithms.HmacSha256),
        });

    private HttpClient Worker(string token)
    {
        var client = api.Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>A new job of the fixture app (tenant A), inserted directly so no other job of the app blocks it.</summary>
    private async Task<Guid> NewJobAsync(string status = JobStatuses.Running, string kind = JobStatuses.KindExplore,
        DateTimeOffset? at = null)
    {
        await using var db = api.DbA();
        var active = await db.Jobs.Where(j => j.AppId == DevSeeder.FixtureAppId && j.Kind == kind && JobStatuses.Active.Contains(j.Status))
            .ToListAsync();
        foreach (var old in active)
        {
            db.Entry(old).Property(j => j.Status).CurrentValue = JobStatuses.Cancelled;
        }

        await db.SaveChangesAsync();
        var job = new Job
        {
            Id = Guid.CreateVersion7(), TenantId = api.TenantA, AppId = DevSeeder.FixtureAppId, Kind = kind, Status = status,
            CreatedAt = at ?? DateTimeOffset.UtcNow, UpdatedAt = at ?? DateTimeOffset.UtcNow,
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    }

    private static StringContent Update(Guid job, string status, string extra = "") => new(
        $$"""{"message_id":"{{Guid.CreateVersion7()}}","sent_at":"2026-12-16T10:00:00Z","schema_version":1,"job_id":"{{job}}","status":"{{status}}"{{extra}}}""",
        Encoding.UTF8, "application/json");

    private const string Progress = ""","progress":{"pages_visited":30,"patterns_found":12,"pages_queued":30,"eta_seconds":600,"pages_per_hour":180.5,"max_pages":300}""";

    [Fact]
    public async Task Worker_reads_the_job_spec_with_published_map_and_rules_but_no_credential()
    {
        var job = await NewJobAsync();
        var spec = await ApiAssert.Ok(await Worker(JobToken(job, api.TenantA)).GetAsync(new Uri(JobPath, UriKind.Relative)));

        Assert.Equal(job, spec.GetProperty("job_id").GetGuid());
        Assert.Equal(api.TenantA, spec.GetProperty("tenant_id").GetGuid());
        Assert.Equal("explore", spec.GetProperty("kind").GetString());
        Assert.Equal(300, spec.GetProperty("max_pages").GetInt32());
        Assert.NotEmpty(spec.GetProperty("app").GetProperty("url_allowlist").EnumerateArray());
        await using (var db = api.DbA())
        {
            var app = await db.TargetApps.AsNoTracking().SingleAsync(a => a.Id == DevSeeder.FixtureAppId);
            Assert.Equal(app.CredentialRef, spec.GetProperty("credential_ref").GetString()); // the reference, never a secret
        }
        Assert.NotEmpty(spec.GetProperty("forbidden_rules").EnumerateArray());
        var map = spec.GetProperty("published_map");
        Assert.NotEmpty(map.GetProperty("pages").EnumerateArray());
        Assert.Empty(map.GetProperty("forbidden_rules").EnumerateArray()); // rules travel once, with "enabled"
        Assert.DoesNotContain("password", spec.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Tokens_are_scoped_to_their_job_and_route()
    {
        var job = await NewJobAsync();
        var uri = new Uri(JobPath, UriKind.Relative);
        Assert.Equal(HttpStatusCode.Forbidden, (await Worker(JobToken(job, api.TenantA, scope: "worker")).GetAsync(uri)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Worker(JobToken(job, api.TenantA, key: "another-signing-key-0123456789abcdefgh")).GetAsync(uri)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Worker(JobToken(job, api.TenantA)).GetAsync(
            new Uri("/internal/v1/worker/session", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Worker(JobToken(job, api.TenantA)).GetAsync(new Uri("/v1/apps", UriKind.Relative))).StatusCode);
        await ApiAssert.NotFound(await Worker(JobToken(job, api.TenantB)).GetAsync(uri)); // RLS: another tenant's token
        await ApiAssert.Problem(await Worker(JobToken(job, api.TenantA)).PostAsync(new Uri(JobPath + "/updates", UriKind.Relative),
            Update(Guid.CreateVersion7(), "running")), HttpStatusCode.BadRequest, "validation_failed");
    }

    [Fact]
    public async Task Progress_draft_and_result_reach_the_job_and_the_finish_is_notified()
    {
        var job = await NewJobAsync();
        var worker = Worker(JobToken(job, api.TenantA));
        Assert.Equal(HttpStatusCode.NoContent,
            (await worker.PostAsync(new Uri(JobPath + "/updates", UriKind.Relative), Update(job, "running", Progress))).StatusCode);

        var running = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/jobs/{job}", UriKind.Relative)));
        Assert.Equal("running", running.GetProperty("status").GetString());
        Assert.Equal(30, running.GetProperty("progress").GetProperty("pages_visited").GetInt32());
        Assert.Equal(50, running.GetProperty("progress").GetProperty("percent").GetInt32()); // 30 of 30 + 30 queued

        var own = $"tenants/{api.TenantA}/explore/{job}/screens/0123abcd.jpg";
        var foreign = $"tenants/{api.TenantB}/explore/{job}/screens/0123abcd.jpg";
        var draft = $$"""
            {"format_version":1,"notes":"Explorer draft","pages":[
              {"page_key":"home","url_pattern":"/","title":"Home","screenshot_ref":"{{own}}"},
              {"page_key":"customers","url_pattern":"/customers","title":"Customers","screenshot_ref":"{{foreign}}"}],
             "features":[{"name":"Customers","page_keys":["customers"]}]}
            """;
        var created = await ApiAssert.Ok(await worker.PostAsync(new Uri(JobPath + "/draft", UriKind.Relative),
            new StringContent(draft, Encoding.UTF8, "application/json")), HttpStatusCode.Created);
        var mapId = created.GetProperty("map_id").GetGuid();
        await ApiAssert.Problem(await worker.PostAsync(new Uri(JobPath + "/draft", UriKind.Relative),
            new StringContent(draft, Encoding.UTF8, "application/json")), HttpStatusCode.Conflict, "conflict");
        await using (var db = api.DbA())
        {
            var map = await db.ProductMaps.AsNoTracking().SingleAsync(m => m.Id == mapId);
            Assert.Equal("draft", map.Status);
            var refs = await db.MapPages.AsNoTracking().Where(p => p.MapId == mapId).ToDictionaryAsync(p => p.PageKey, p => p.ScreenshotRef);
            Assert.Equal(own, refs["home"]);
            Assert.Null(refs["customers"]); // another tenant's prefix is dropped
        }

        var result = ""","result":{"diff":{"pages_added":[{"page_key":"x"}],"playbooks_at_risk":["pb.a"]}}""";
        Assert.Equal(HttpStatusCode.NoContent, (await worker.PostAsync(new Uri(JobPath + "/updates", UriKind.Relative),
            Update(job, "succeeded", Progress + result + $",\"draft_map_id\":\"{mapId}\""))).StatusCode);

        var done = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/jobs/{job}", UriKind.Relative)));
        Assert.Equal("succeeded", done.GetProperty("status").GetString());
        Assert.Equal(100, done.GetProperty("progress").GetProperty("percent").GetInt32());
        Assert.Equal(mapId, done.GetProperty("draft_map_id").GetGuid());
        var notice = Assert.Single(api.Fakes.Notices, n => n.JobId == job);
        Assert.Equal(("succeeded", DevSeeder.FixtureAppId), (notice.Status, notice.AppId));
        Assert.Equal(["map_diff", "playbook_at_risk"], notice.Alerts.Select(a => a.Kind));

        // Ended: no more updates, no spec.
        await ApiAssert.Problem(await worker.PostAsync(new Uri(JobPath + "/updates", UriKind.Relative), Update(job, "running")),
            HttpStatusCode.Conflict, "conflict");
        await ApiAssert.Problem(await worker.GetAsync(new Uri(JobPath, UriKind.Relative)), HttpStatusCode.Conflict, "conflict");
    }

    [Fact]
    public async Task A_failed_job_keeps_its_error_and_is_notified()
    {
        var job = await NewJobAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await Worker(JobToken(job, api.TenantA)).PostAsync(
            new Uri(JobPath + "/updates", UriKind.Relative), Update(job, "failed", ""","error":"LOGIN_FAILED: TimeoutError" """))).StatusCode);
        var done = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/jobs/{job}", UriKind.Relative)));
        Assert.Equal("LOGIN_FAILED: TimeoutError", done.GetProperty("error").GetString());
        Assert.Contains(api.Fakes.Notices, n => n.JobId == job && n.Status == "failed" && n.Error == "LOGIN_FAILED: TimeoutError");
    }

    [Fact]
    public async Task A_replay_job_cannot_add_a_draft_map()
    {
        var job = await NewJobAsync(kind: JobStatuses.KindPlaybookReplay);
        await ApiAssert.Problem(await Worker(JobToken(job, api.TenantA)).PostAsync(new Uri(JobPath + "/draft", UriKind.Relative),
            new StringContent("{}", Encoding.UTF8, "application/json")), HttpStatusCode.Conflict, "conflict");
    }

    [Fact]
    public async Task Dispatch_store_marks_dispatched_jobs_running_and_the_sweep_offers_queued_and_fails_lost_ones()
    {
        var queued = await NewJobAsync(JobStatuses.Queued, JobStatuses.KindPlaybookReplay, DateTimeOffset.UtcNow.AddMinutes(-2));
        var lost = await NewJobAsync(JobStatuses.Running, JobStatuses.KindExplore, DateTimeOffset.UtcNow.AddMinutes(-30));
        var store = api.Factory.Services.GetRequiredService<JobDispatchStore>();
        Assert.Equal("in", await store.RegionOfAsync(api.TenantA, default));
        Assert.Null(await store.RegionOfAsync(Guid.CreateVersion7(), default));

        var dispatcher = new RecordingDispatcher(store);
        var sweeper = new ExploreDispatchSweeper(store, dispatcher, api.Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, NullLogger<ExploreDispatchSweeper>.Instance);
        var (dispatched, _) = await sweeper.RunOnceAsync(default); // the hosted sweep may fail the lost job first

        Assert.Contains(queued, dispatcher.Offered);
        Assert.True(dispatched >= 1);
        await using var db = api.DbA();
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.Id == queued || j.Id == lost).ToDictionaryAsync(j => j.Id);
        Assert.Equal(JobStatuses.Running, jobs[queued].Status);
        Assert.NotNull(jobs[queued].StartedAt);
        Assert.Equal(JobStatuses.Failed, jobs[lost].Status);
        Assert.Equal(ExploreDispatchSweeper.WorkerLostError, jobs[lost].Error);
        Assert.Contains(api.Fakes.Notices, n => n.JobId == lost && n.Status == "failed");
        Assert.False(await store.MarkDispatchedAsync(queued, DateTimeOffset.UtcNow, default)); // no longer queued
    }

    [Fact]
    public async Task Sweep_fails_explorer_jobs_nobody_took_within_the_expiry_and_leaves_other_kinds_and_young_jobs()
    {
        var expired = await NewJobAsync(JobStatuses.Queued, JobStatuses.KindExplore, DateTimeOffset.UtcNow.AddHours(-2));
        var young = await NewJobAsync(JobStatuses.Queued, JobStatuses.KindPlaybookReplay, DateTimeOffset.UtcNow.AddMinutes(-5));
        var testJob = await NewJobAsync(JobStatuses.Queued, JobStatuses.KindTestLogin, DateTimeOffset.UtcNow.AddHours(-2));
        var store = api.Factory.Services.GetRequiredService<JobDispatchStore>();
        var stub = new PendingExploreDispatcher(NullLogger<PendingExploreDispatcher>.Instance);
        var sweeper = new ExploreDispatchSweeper(store, stub, api.Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System, NullLogger<ExploreDispatchSweeper>.Instance);

        var (dispatched, _) = await sweeper.RunOnceAsync(default);

        Assert.Equal(0, dispatched); // the local stub never offers jobs again
        Assert.DoesNotContain(await store.QueuedAsync(DateTimeOffset.UtcNow, 100, default), j => j.Id == testJob);
        await using var db = api.DbA();
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.Id == expired || j.Id == young || j.Id == testJob)
            .ToDictionaryAsync(j => j.Id);
        Assert.Equal(JobStatuses.Failed, jobs[expired].Status);
        Assert.Equal(ExploreDispatchSweeper.NoWorkerError, jobs[expired].Error);
        Assert.Contains(api.Fakes.Notices, n => n.JobId == expired && n.Status == "failed");
        Assert.Equal(JobStatuses.Queued, jobs[young].Status);
        Assert.NotEqual(ExploreDispatchSweeper.NoWorkerError, jobs[testJob].Error);

        foreach (var id in new[] { young, testJob }) // leave no active job behind for other tests
        {
            await db.Jobs.Where(j => j.Id == id && JobStatuses.Active.Contains(j.Status))
                .ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, JobStatuses.Cancelled));
        }
    }

    /// <summary>Stands in for the Orchestrator: every job is taken, and marked running as the real dispatcher does.</summary>
    private sealed class RecordingDispatcher(JobDispatchStore store) : IExploreDispatcher
    {
        public List<Guid> Offered { get; } = [];

        public async Task<bool> DispatchAsync(Job job, CancellationToken ct)
        {
            Offered.Add(job.Id);
            return await store.MarkDispatchedAsync(job.Id, DateTimeOffset.UtcNow, ct);
        }
    }
}
