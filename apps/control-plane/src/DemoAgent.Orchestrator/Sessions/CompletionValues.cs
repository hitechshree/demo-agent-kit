using DemoAgent.Shared.Contracts;

namespace DemoAgent.Orchestrator.Sessions;

/// <summary>
/// The values of a SessionCompleted message as stored: bounded numbers, and object refs only when they lie under the
/// session's own tenant (<c>tenants/&lt;tenant_id&gt;/</c>), so a worker cannot point a session at another tenant's
/// transcript or recording or write absurd usage (ADR 0014).
/// </summary>
public static class CompletionValues
{
    public const int MaxDurationSeconds = 24 * 60 * 60;
    public const decimal MaxCostUsd = 10_000m;
    private const int MaxRefLength = 500;

    public static int DurationSeconds(Usage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return (int)Math.Clamp(Math.Round(usage.DurationS), 0, MaxDurationSeconds);
    }

    public static decimal CostUsd(double cost) =>
        double.IsFinite(cost) ? Math.Clamp((decimal)Math.Clamp(cost, 0, (double)MaxCostUsd), 0, MaxCostUsd) : 0;

    public static Usage Bounded(Usage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        static double B(double v) => double.IsFinite(v) ? Math.Clamp(v, 0, 1e12) : 0;
        return new Usage(B(usage.DurationS), B(usage.LlmInputTokens), B(usage.LlmOutputTokens), B(usage.MeetingMinutes),
            B(usage.Screenshots), B(usage.SpeakingS), B(usage.SttSeconds), B(usage.TtsChars));
    }

    public static string? TenantRef(string? reference, Guid tenantId) =>
        reference is { Length: > 0 and <= MaxRefLength } r
        && r.StartsWith("tenants/" + tenantId.ToString("D") + "/", StringComparison.Ordinal)
        && !r.Contains("..", StringComparison.Ordinal)
            ? r
            : null;
}
