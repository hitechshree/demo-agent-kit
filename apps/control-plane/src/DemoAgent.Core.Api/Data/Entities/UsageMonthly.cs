namespace DemoAgent.Core.Api.Data.Entities;

/// <summary>Usage totals of a tenant for one month (core.usage_monthly; key is TenantId + Month).</summary>
public sealed class UsageMonthly
{
    public required Guid TenantId { get; init; }
    public required DateOnly Month { get; init; }
    public decimal Minutes { get; init; }
    public int Sessions { get; init; }
    public decimal MeetingMinutes { get; init; }
    public decimal CostUsd { get; init; }
    public DateTimeOffset? Alert80SentAt { get; init; }
    public DateTimeOffset? Alert100SentAt { get; init; }

    /// <summary>Pages sent to Sarvam Document AI this month (Ingestion's page cap, ADR 0037).</summary>
    public int DocParsePages { get; init; }
}
