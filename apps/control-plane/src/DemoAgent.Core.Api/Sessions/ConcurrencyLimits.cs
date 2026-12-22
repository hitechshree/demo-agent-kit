using System.Globalization;

namespace DemoAgent.Core.Api.Sessions;

/// <summary>
/// Concurrent-session limits of 03-api.md section 2: per visitor email and per tenant plan. The plan limits are an
/// assumption until billing defines them (ADR 0013): PLAN_CONCURRENT_SESSIONS="starter=2,growth=5,...".
/// </summary>
public sealed class ConcurrencyLimits
{
    public const int DefaultPerVisitor = 3;

    /// <summary>Sessions older than this no longer count as open (a stuck session must not block a tenant forever).</summary>
    public static readonly TimeSpan OpenWindow = TimeSpan.FromHours(2);

    public static readonly IReadOnlyList<string> OpenStatuses = ["requested", "assigned", "live", "ending"];

    private static readonly Dictionary<string, int> DefaultPlans = new(StringComparer.Ordinal)
    {
        ["starter"] = 2, ["growth"] = 5, ["enterprise"] = 20, ["internal"] = 5,
    };

    private readonly Dictionary<string, int> _plans;

    private readonly TimeProvider _clock;

    public ConcurrencyLimits(string? plans, int perVisitor = DefaultPerVisitor, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        ArgumentOutOfRangeException.ThrowIfLessThan(perVisitor, 1);
        PerVisitor = perVisitor;
        _plans = new Dictionary<string, int>(DefaultPlans, StringComparer.Ordinal);
        foreach (var pair in (plans ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var limit) || limit < 1)
            {
                throw new FormatException($"PLAN_CONCURRENT_SESSIONS entry '{pair}' must look like plan=number.");
            }

            _plans[parts[0]] = limit;
        }
    }

    public int PerVisitor { get; }

    public DateTimeOffset Now() => _clock.GetUtcNow();

    public int ForPlan(string plan) => _plans.TryGetValue(plan, out var limit) ? limit : DefaultPlans["starter"];
}
