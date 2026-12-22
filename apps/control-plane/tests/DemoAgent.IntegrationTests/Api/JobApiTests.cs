using System.Net;
using System.Text.Json;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Jobs;
using DemoAgent.Core.Api.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class JobApiTests(ApiFixture api)
{
    private async Task<Guid> NewAppAsync(string name)
    {
        var created = await ApiAssert.Ok(await api.Client(R.Admin).PostJson("/v1/apps", AppApiTests.NewApp(name)), HttpStatusCode.Created);
        return created.GetProperty("id").GetGuid();
    }

    private async Task<Guid> StartAsync(Guid appId)
    {
        var response = await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{appId}/explore", UriKind.Relative), null);
        var body = await ApiAssert.Ok(response, HttpStatusCode.Accepted);
        var jobId = body.GetProperty("job_id").GetGuid();
        Assert.Equal($"/v1/jobs/{jobId}", response.Headers.Location?.ToString());
        return jobId;
    }

    [Fact]
    public async Task Admin_starts_an_explore_job_and_viewer_reads_its_progress()
    {
        var appId = await NewAppAsync("Explore me");
        var jobId = await StartAsync(appId);

        var job = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/jobs/{jobId}", UriKind.Relative)));
        Assert.Equal("queued", job.GetProperty("status").GetString()); // dispatcher stub: no explore pool yet
        Assert.Equal("explore", job.GetProperty("kind").GetString());
        Assert.Equal("manual", job.GetProperty("trigger").GetString());
        Assert.Equal(appId, job.GetProperty("app_id").GetGuid());
        Assert.Equal(JsonValueKind.Object, job.GetProperty("progress").ValueKind);

        await using var db = api.DbA();
        Assert.True(await db.AuditLog.AnyAsync(a => a.Action == "job.explore" && a.EntityId == appId));
    }

    [Fact]
    public async Task Second_explore_while_one_is_active_is_a_conflict_and_roles_and_tenants_are_enforced()
    {
        var appId = await NewAppAsync("Busy app");
        await StartAsync(appId);
        await ApiAssert.Problem(await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{appId}/explore", UriKind.Relative), null),
            HttpStatusCode.Conflict, "conflict");
        await ApiAssert.Forbidden(await api.Client(R.Editor).PostAsync(new Uri($"/v1/apps/{appId}/explore", UriKind.Relative), null));
        await ApiAssert.NotFound(await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{api.AppB}/explore", UriKind.Relative), null));
        await ApiAssert.NotFound(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/jobs/{Guid.CreateVersion7()}", UriKind.Relative)));
    }

    [Fact]
    public async Task Other_tenants_cannot_read_a_job()
    {
        var jobId = await StartAsync(await NewAppAsync("Private"));
        await ApiAssert.NotFound(await api.Client(R.Owner, api.TenantB).GetAsync(new Uri($"/v1/jobs/{jobId}", UriKind.Relative)));
    }

    [Fact]
    public async Task Recorder_applies_progress_and_result_with_alerts_and_rejects_bad_transitions()
    {
        var appId = await NewAppAsync("Recorded");
        var jobId = await StartAsync(appId);
        await using (var db = api.DbA())
        {
            var recorder = new JobProgressRecorder(db, TimeProvider.System, NullLogger<JobProgressRecorder>.Instance);
            Assert.True(await recorder.RecordAsync(jobId, new JobUpdate("running", new JobProgress(12, 5, 30, 600, 180.5, 300), null, null, null), default));
            Assert.False(await recorder.RecordAsync(jobId, new JobUpdate("queued", null, null, null, null), default));
            Assert.False(await recorder.RecordAsync(Guid.CreateVersion7(), new JobUpdate("running", null, null, null, null), default));
            var result = JsonDocument.Parse("""{"diff": {"pages_added": [{"page_key": "x"}], "playbooks_at_risk": ["pb.a"]}}""").RootElement;
            Assert.True(await recorder.RecordAsync(jobId, new JobUpdate("succeeded", new JobProgress(40, 9, 0, 0, 200, 300), result,
                null, Guid.CreateVersion7()), default));
        }

        var job = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/jobs/{jobId}", UriKind.Relative)));
        Assert.Equal("succeeded", job.GetProperty("status").GetString());
        Assert.Equal(40, job.GetProperty("progress").GetProperty("pages_visited").GetInt32());
        Assert.Equal(9, job.GetProperty("progress").GetProperty("patterns_found").GetInt32());
        Assert.Equal(JsonValueKind.Null, job.GetProperty("draft_map_id").ValueKind); // not a map of this app
        var alerts = job.GetProperty("result").GetProperty("alerts").EnumerateArray().Select(a => a.GetProperty("kind").GetString()).ToList();
        Assert.Equal(["map_diff", "playbook_at_risk"], alerts);
        Assert.NotEqual(JsonValueKind.Null, job.GetProperty("finished_at").ValueKind);

        // A finished job takes no more updates, so a new explore can start.
        await StartAsync(appId);
    }

    [Fact]
    public async Task Schedule_queues_weekly_explore_and_nightly_replay_once_per_app()
    {
        using var scope = api.Factory.Services.CreateScope();
        var service = ActivatorUtilities.CreateInstance<ExploreScheduleService>(scope.ServiceProvider,
            NullLogger<ExploreScheduleService>.Instance);
        await service.RunOnceAsync(default);
        var again = await service.RunOnceAsync(default);

        await using var db = api.DbA();
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.AppId == DevSeeder.FixtureAppId && j.Trigger == "schedule").ToListAsync();
        Assert.Single(jobs, j => j.Kind == JobStatuses.KindExplore);
        var publishedPlaybooks = await db.Playbooks.CountAsync(p => p.AppId == DevSeeder.FixtureAppId && p.Status == "published");
        Assert.Equal(publishedPlaybooks > 0 ? 1 : 0, jobs.Count(j => j.Kind == JobStatuses.KindPlaybookReplay));
        Assert.DoesNotContain(jobs, j => j.TenantId != api.TenantA);
        Assert.Equal(0, again);
        await using var b = api.Db.CreateDb(DemoAgent.IntegrationTests.Database.Roles.App, api.TenantB);
        Assert.Empty(await b.Jobs.Where(j => j.AppId == api.AppB).ToListAsync()); // no published map
    }
}
