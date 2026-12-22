using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Which jobs are due (task 3.1 item 3): a weekly explorer re-run per app with a published map, and a nightly replay of
/// the published playbooks. Never a second job of a kind while one is queued or running. Pure: the clock is a parameter.
/// </summary>
public static class ExploreSchedule
{
    public static readonly TimeSpan ExploreEvery = TimeSpan.FromDays(7);
    public static readonly TimeSpan ReplayEvery = TimeSpan.FromDays(1);

    public static IReadOnlyList<(ScheduleCandidate App, string Kind)> Due(IEnumerable<ScheduleCandidate> apps, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(apps);
        var due = new List<(ScheduleCandidate, string)>();
        foreach (var app in apps.Where(a => a.HasPublishedMap))
        {
            if (IsDue(app.LastExploreAt, ExploreEvery, now) && !app.ActiveKinds.Contains(JobStatuses.KindExplore))
            {
                due.Add((app, JobStatuses.KindExplore));
            }

            if (app.PublishedPlaybooks > 0 && IsDue(app.LastReplayAt, ReplayEvery, now)
                && !app.ActiveKinds.Contains(JobStatuses.KindPlaybookReplay))
            {
                due.Add((app, JobStatuses.KindPlaybookReplay));
            }
        }

        return due;
    }

    // A little slack so an hourly tick does not drift a daily job by an hour every day.
    private static bool IsDue(DateTimeOffset? last, TimeSpan every, DateTimeOffset now) =>
        last is null || now - last.Value >= every - TimeSpan.FromMinutes(30);
}
