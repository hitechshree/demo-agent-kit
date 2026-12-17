namespace DemoAgent.Core.Api.Jobs;

/// <summary>One target app as the scheduler sees it: published map, published playbooks, last scheduled runs, active jobs.</summary>
public sealed record ScheduleCandidate(
    Guid TenantId,
    Guid AppId,
    bool HasPublishedMap,
    int PublishedPlaybooks,
    DateTimeOffset? LastExploreAt,
    DateTimeOffset? LastReplayAt,
    IReadOnlyCollection<string> ActiveKinds);
