using DemoAgent.Shared.Metering;

namespace DemoAgent.PostProcessing.Metering;

/// <summary>Usage metering storage (core.usage_monthly). Every call runs under <c>tenantId</c> (RLS).</summary>
public interface IUsageStore
{
    /// <summary>
    /// Adds an ended session's billed minutes and cost to its UTC month, once: the session's <c>metered_at</c> is set
    /// in the same transaction, so a redelivered message changes nothing.
    /// </summary>
    Task<MeterResult> MeterAsync(Guid tenantId, Guid sessionId, CancellationToken ct);

    /// <summary>Marks the alert of <paramref name="level"/> sent for the month; false when it was already marked.</summary>
    Task<bool> ClaimAlertAsync(Guid tenantId, DateOnly month, UsageAlertLevel level, CancellationToken ct);

    /// <summary>Clears a claim whose email could not be sent, so the next metered session tries again.</summary>
    Task ReleaseAlertAsync(Guid tenantId, DateOnly month, UsageAlertLevel level, CancellationToken ct);

    /// <summary>Email addresses of the tenant's owners and admins (at most 20).</summary>
    Task<IReadOnlyList<string>> AlertRecipientsAsync(Guid tenantId, CancellationToken ct);
}
