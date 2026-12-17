using System.Text.Json;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Jobs;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Jobs;

public sealed class ExploreJobUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 3, 0, 0, TimeSpan.Zero);

    private static ScheduleCandidate App(bool published = true, int playbooks = 2, DateTimeOffset? explore = null,
        DateTimeOffset? replay = null, params string[] active) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), published, playbooks, explore, replay, active);

    [Fact]
    public void New_published_app_gets_explore_and_replay()
    {
        var due = ExploreSchedule.Due([App()], Now);
        Assert.Equal([JobStatuses.KindExplore, JobStatuses.KindPlaybookReplay], due.Select(d => d.Kind));
    }

    [Fact]
    public void Explore_is_weekly_and_replay_nightly()
    {
        var recent = App(explore: Now.AddDays(-3), replay: Now.AddHours(-23.6));
        Assert.Equal([JobStatuses.KindPlaybookReplay], ExploreSchedule.Due([recent], Now).Select(d => d.Kind));
        var fresh = App(explore: Now.AddDays(-1), replay: Now.AddHours(-2));
        Assert.Empty(ExploreSchedule.Due([fresh], Now));
        var stale = App(explore: Now.AddDays(-7), replay: Now.AddHours(-2));
        Assert.Equal([JobStatuses.KindExplore], ExploreSchedule.Due([stale], Now).Select(d => d.Kind));
    }

    [Fact]
    public void Unpublished_apps_apps_without_playbooks_and_active_jobs_are_skipped()
    {
        Assert.Empty(ExploreSchedule.Due([App(published: false)], Now));
        Assert.Equal([JobStatuses.KindExplore], ExploreSchedule.Due([App(playbooks: 0)], Now).Select(d => d.Kind));
        Assert.Empty(ExploreSchedule.Due([App(active: [JobStatuses.KindExplore, JobStatuses.KindPlaybookReplay])], Now));
    }

    [Theory]
    [InlineData("queued", "running", true)]
    [InlineData("queued", "failed", true)]
    [InlineData("running", "running", true)]
    [InlineData("running", "succeeded", true)]
    [InlineData("running", "cancelled", true)]
    [InlineData("succeeded", "running", false)]
    [InlineData("failed", "succeeded", false)]
    [InlineData("queued", "succeeded", false)]
    [InlineData("running", "queued", false)]
    public void Transitions(string from, string to, bool allowed) => Assert.Equal(allowed, JobTransitions.CanMove(from, to));

    [Fact]
    public void Progress_from_a_worker_is_clamped()
    {
        var p = new JobProgress(-5, 99_999, -1, 999_999, double.NaN, 0).Clamped();
        Assert.Equal(new JobProgress(0, JobProgress.MaxPagesCap, 0, JobProgress.MaxEtaSeconds, null, 1), p);
        Assert.Null(new JobProgress(1, 1, 1, null, null, 300).Clamped().EtaSeconds);
    }

    [Fact]
    public void Alerts_from_diff_and_replay_results()
    {
        var explore = JsonDocument.Parse("""
            {"diff": {"pages_added": [{}], "pages_removed": [], "pages_changed": [{}, {}], "playbooks_at_risk": ["pb.a", 3]}}
            """).RootElement;
        var alerts = JobAlerts.From(explore);
        Assert.Equal(["map_diff", "playbook_at_risk"], alerts.Select(a => a.Kind));
        Assert.Contains("1 new, 0 missing, 2 changed", alerts[0].Message, StringComparison.Ordinal);
        Assert.Equal("pb.a", alerts[1].PlaybookKey);

        var replay = JsonDocument.Parse("""{"results": [], "broken": ["pb.b"]}""").RootElement;
        Assert.Equal("playbook_broken", Assert.Single(JobAlerts.From(replay)).Kind);
        Assert.Empty(JobAlerts.From(JsonDocument.Parse("""{"diff": {"pages_added": []}}""").RootElement));
        Assert.Empty(JobAlerts.From(JsonDocument.Parse("[]").RootElement));
        Assert.Empty(JobAlerts.From(null));
    }

    [Fact]
    public async Task Pending_dispatcher_leaves_the_job_queued()
    {
        var dispatcher = new PendingExploreDispatcher(NullLogger<PendingExploreDispatcher>.Instance);
        var job = new Job { Id = Guid.CreateVersion7(), TenantId = Guid.CreateVersion7(), AppId = Guid.CreateVersion7(), Kind = "explore" };
        Assert.False(await dispatcher.DispatchAsync(job, default));
        Assert.Equal(JobStatuses.Queued, job.Status);
    }
}
