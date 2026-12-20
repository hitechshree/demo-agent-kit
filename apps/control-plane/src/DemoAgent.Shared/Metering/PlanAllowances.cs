using System.Globalization;

namespace DemoAgent.Shared.Metering;

/// <summary>
/// Monthly minutes per plan (ADR 0027). The built-in values are an assumption until billing defines them
/// (starter 300, growth 1500, enterprise 10000, internal 1000); <c>PLAN_MINUTES_ALLOWANCE="starter=300,growth=1500"</c>
/// overrides them. A tenant's own <c>monthly_minutes_allowance</c>, when set, wins over its plan.
/// </summary>
public sealed class PlanAllowances
{
    public const string SettingName = "PLAN_MINUTES_ALLOWANCE";
    public const int MaxMinutes = 10_000_000;

    private static readonly Dictionary<string, int> DefaultPlans = new(StringComparer.Ordinal)
    {
        ["starter"] = 300, ["growth"] = 1500, ["enterprise"] = 10_000, ["internal"] = 1000,
    };

    private readonly Dictionary<string, int> _plans;

    /// <summary>Parses the setting; throws <see cref="FormatException"/> on an entry that is not <c>plan=minutes</c>.</summary>
    public PlanAllowances(string? setting)
    {
        _plans = new Dictionary<string, int>(DefaultPlans, StringComparer.Ordinal);
        foreach (var pair in (setting ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length == 0
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes > MaxMinutes)
            {
                throw new FormatException($"{SettingName} entry '{pair}' must look like plan=minutes.");
            }

            _plans[parts[0]] = minutes;
        }
    }

    /// <summary>The allowance of a tenant: its own override when set, else its plan's (unknown plans get starter's).</summary>
    public int For(string plan, int? tenantOverride) =>
        tenantOverride is >= 0 and var own ? own : _plans.TryGetValue(plan, out var minutes) ? minutes : _plans["starter"];
}
