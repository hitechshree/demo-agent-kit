namespace DemoAgent.PostProcessing.Metering;

/// <summary>A tenant's usage row for one month, with what the alerts need from the tenant.</summary>
public sealed record UsageMonth(
    DateOnly Month, decimal Minutes, string Plan, int? AllowanceOverride, bool HardStop, string TenantName,
    DateTimeOffset? Alert80SentAt, DateTimeOffset? Alert100SentAt);
