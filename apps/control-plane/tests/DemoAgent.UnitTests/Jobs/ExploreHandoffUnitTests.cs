using System.Security.Claims;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Endpoints;
using DemoAgent.Core.Api.Jobs;
using DemoAgent.Shared.Auth;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Jobs;

/// <summary>ADR 0043: progress percentage, notifier, screenshot ref policy and job-token claims.</summary>
public sealed class ExploreHandoffUnitTests
{
    [Theory]
    [InlineData(0, 0, 300, "running", 0)]
    [InlineData(30, 30, 300, "running", 50)]
    [InlineData(150, 900, 300, "running", 50)] // capped by max_pages
    [InlineData(40, 0, 300, "running", 99)] // queue empty but not finished yet
    [InlineData(40, 5, 300, "succeeded", 100)]
    public void Percent_follows_the_page_budget(int visited, int queued, int max, string status, int percent)
    {
        var progress = new JobProgress(visited, 1, queued, 10, 1.5, max).ForStatus(status);
        Assert.Equal(percent, progress.Percent);
        if (status == JobStatuses.Succeeded)
        {
            Assert.Equal((0, 0), (progress.PagesQueued, progress.EtaSeconds));
        }
    }

    [Fact]
    public void Worker_values_are_clamped_including_percent()
    {
        var clamped = new JobProgress(-5, 99_999, -1, -3, double.NaN, 0, 250).Clamped();
        Assert.Equal((0, JobProgress.MaxPagesCap, 0, 0, null, 1, 100),
            (clamped.PagesVisited, clamped.PatternsFound, clamped.PagesQueued, clamped.EtaSeconds, clamped.PagesPerHour, clamped.MaxPages,
                clamped.Percent));
    }

    [Fact]
    public async Task Logging_notifier_accepts_notices_with_alerts()
    {
        var notifier = new LoggingJobNotifier(NullLogger<LoggingJobNotifier>.Instance);
        await notifier.NotifyAsync(new JobNotice(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "explore", "failed",
            "EXPLORE_FAILED: TimeoutError", [new JobAlert("playbook_broken", "x", "pb.a")]), default);
        await Assert.ThrowsAsync<ArgumentNullException>(() => notifier.NotifyAsync(null!, default));
    }

    [Fact]
    public void Only_screens_under_the_jobs_own_prefix_are_kept()
    {
        var tenant = Guid.CreateVersion7();
        var job = Guid.CreateVersion7();
        var prefix = ExploreWorkerEndpoints.ScreenPrefix(tenant, job);
        Assert.True(ExploreWorkerEndpoints.IsOwnScreen(prefix + "0123abcd.jpg", tenant, job));
        Assert.False(ExploreWorkerEndpoints.IsOwnScreen(prefix + "../../x.jpg", tenant, job));
        Assert.False(ExploreWorkerEndpoints.IsOwnScreen(prefix + "x.png", tenant, job));
        Assert.False(ExploreWorkerEndpoints.IsOwnScreen(ExploreWorkerEndpoints.ScreenPrefix(Guid.CreateVersion7(), job) + "a.jpg", tenant, job));
        Assert.False(ExploreWorkerEndpoints.IsOwnScreen(null, tenant, job));
        Assert.False(ExploreWorkerEndpoints.IsOwnScreen("screens/a.jpg", tenant, job));
    }

    [Fact]
    public void Job_claims_need_a_job_and_a_tenant()
    {
        var job = Guid.CreateVersion7();
        var tenant = Guid.CreateVersion7();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(WorkerTokens.JobClaim, job.ToString()), new Claim(WorkerTokens.TenantClaim, tenant.ToString())], "test"));
        Assert.Equal((job, tenant), WorkerAuth.JobClaims(user));
        Assert.Null(WorkerAuth.JobClaims(new ClaimsPrincipal(new ClaimsIdentity([new Claim(WorkerTokens.JobClaim, job.ToString())], "t"))));
        Assert.Null(WorkerAuth.JobClaims(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(WorkerTokens.JobClaim, Guid.Empty.ToString()), new Claim(WorkerTokens.TenantClaim, tenant.ToString())], "t"))));
    }
}
