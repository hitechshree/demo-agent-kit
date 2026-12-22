namespace DemoAgent.Shared.Metering;

/// <summary>Where a tenant's month stands against its minutes allowance (ADR 0027).</summary>
public enum UsageAlertLevel
{
    /// <summary>Below 80 % of the allowance.</summary>
    None = 0,

    /// <summary>At or above 80 %, below 100 %.</summary>
    Warning = 80,

    /// <summary>At or above 100 %.</summary>
    Reached = 100,
}
