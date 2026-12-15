namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>Job kinds and statuses of core.jobs (CHECK constraints in 0006_explore_jobs_up.sql).</summary>
public static class JobStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";

    public const string KindExplore = "explore";
    public const string KindPlaybookReplay = "playbook_replay";

    public static readonly string[] Active = [Queued, Running];
    public static readonly string[] Final = [Succeeded, Failed, Cancelled];
}
