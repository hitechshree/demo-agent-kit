namespace DemoAgent.Core.Api.Tenants;

/// <summary>A tenant row as the ops API shows it (ADR 0041).</summary>
public sealed record TenantRecord(
    Guid Id, string Name, string Slug, string Plan, string Region, int MonthlyMinutesAllowance, bool HardStopAtAllowance,
    string Status, DateTimeOffset? SuspendedAt, string? WidgetKey, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>A new tenant: settings chosen by the operator; the id and widget key are generated.</summary>
public sealed record TenantDraft(
    string Name, string Slug, string Plan, string Region, int MonthlyMinutesAllowance, bool HardStopAtAllowance,
    IReadOnlyList<string> AllowedWidgetOrigins);

/// <summary>The first owner of a new tenant, invited by email (bound to an IdP subject at first sign-in).</summary>
public sealed record OwnerInvite(string Email, string DisplayName);

/// <summary>A plan change: the plan and, when given, its minutes allowance and hard stop.</summary>
public sealed record PlanChange(string Plan, int? MonthlyMinutesAllowance, bool? HardStopAtAllowance);
