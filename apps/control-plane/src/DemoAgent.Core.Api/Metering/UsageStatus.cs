using DemoAgent.Shared.Metering;

namespace DemoAgent.Core.Api.Metering;

/// <summary>A tenant's current month against its allowance (ADR 0027).</summary>
public sealed record UsageStatus(
    DateOnly Month, string Plan, decimal MinutesUsed, int Allowance, int Sessions, decimal CostUsd, bool HardStop,
    DateTimeOffset? Alert80SentAt, DateTimeOffset? Alert100SentAt)
{
    public int Percent => UsageMath.Percent(MinutesUsed, Allowance);

    public UsageAlertLevel Level => UsageMath.Level(MinutesUsed, Allowance);

    /// <summary>True when new sessions are refused: the hard stop is on and the allowance is used up.</summary>
    public bool Blocked => HardStop && UsageMath.IsExhausted(MinutesUsed, Allowance);
}
