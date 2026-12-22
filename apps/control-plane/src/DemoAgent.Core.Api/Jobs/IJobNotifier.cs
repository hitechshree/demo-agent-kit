namespace DemoAgent.Core.Api.Jobs;

/// <summary>
/// Delivers explorer alerts (job finished or failed, map diff, playbooks at risk or broken) to the tenant's admins.
/// Integrations (task 3.3) is not on main yet, so the only adapter logs the notice (<see cref="LoggingJobNotifier"/>);
/// the Integrations adapter replaces it (ADR 0043).
/// </summary>
public interface IJobNotifier
{
    Task NotifyAsync(JobNotice notice, CancellationToken ct);
}
