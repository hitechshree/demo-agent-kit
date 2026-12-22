namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>A company that buys the product (core.tenants). RLS: id = app.tenant_id.</summary>
public sealed class Tenant
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Slug { get; init; }
    public string Plan { get; init; } = "starter";
    public string Region { get; init; } = "in";
    /// <summary>Own minutes allowance; null means the plan's (PLAN_MINUTES_ALLOWANCE, ADR 0027).</summary>
    public int? MonthlyMinutesAllowance { get; init; }
    public bool HardStopAtAllowance { get; init; }
    public int DataRetentionDays { get; init; } = 90;
    public bool RecordingEnabled { get; init; } = true;
    public bool MeetingRecordingEnabled { get; init; }
    public string[] AllowedWidgetOrigins { get; init; } = [];

    /// <summary>Publishable widget key (<c>pk_live_...</c>); public by design, resolved before a tenant is known.</summary>
    public string? WidgetKey { get; init; }

    /// <summary><c>active</c> or <c>suspended</c> (ADR 0041); changed only by the ops API.</summary>
    public string Status { get; init; } = TenantStatuses.Active;
    public DateTimeOffset? SuspendedAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}
