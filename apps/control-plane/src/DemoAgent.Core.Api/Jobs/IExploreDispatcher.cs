using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Jobs;

/// <summary>Hands a queued explore or replay job to an explore worker (MODE=explore, 04-worker.md section 15).</summary>
public interface IExploreDispatcher
{
    /// <summary>True when a worker took the job; false leaves it queued (it is offered again later).</summary>
    Task<bool> DispatchAsync(Job job, CancellationToken ct);
}
