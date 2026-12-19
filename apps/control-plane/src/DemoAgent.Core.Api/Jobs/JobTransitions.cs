using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>Allowed status changes of a job: queued -> running -> succeeded | failed; queued | running -> cancelled.</summary>
public static class JobTransitions
{
    public static bool CanMove(string from, string to) => (from, to) switch
    {
        (JobStatuses.Queued, JobStatuses.Running) => true,
        (JobStatuses.Queued, JobStatuses.Failed) => true,
        (JobStatuses.Running, JobStatuses.Running) => true, // progress update
        (JobStatuses.Running, JobStatuses.Succeeded) => true,
        (JobStatuses.Running, JobStatuses.Failed) => true,
        (JobStatuses.Queued or JobStatuses.Running, JobStatuses.Cancelled) => true,
        _ => false,
    };
}
