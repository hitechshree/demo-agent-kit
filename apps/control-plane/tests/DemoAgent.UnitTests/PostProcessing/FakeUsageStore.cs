extern alias postprocessing;

using DemoAgent.Shared.Metering;
using postprocessing::DemoAgent.PostProcessing.Metering;

namespace DemoAgent.UnitTests.PostProcessing;

/// <summary>In-memory usage store: each metered session adds its minutes once; alert claims are kept per level.</summary>
internal sealed class FakeUsageStore : IUsageStore
{
    public Dictionary<Guid, int> EndedSessions { get; } = [];

    public HashSet<Guid> Metered { get; } = [];

    public UsageMonth Month { get; set; } = new(new DateOnly(2026, 12, 1), 0m, "starter", null, false, "Acme", null, null);

    public List<string> Recipients { get; } = ["owner@acme.test"];

    public List<UsageAlertLevel> Released { get; } = [];

    public int MeterCalls { get; private set; }

    public Task<MeterResult> MeterAsync(Guid tenantId, Guid sessionId, CancellationToken ct)
    {
        MeterCalls++;
        if (!EndedSessions.TryGetValue(sessionId, out var minutes))
        {
            return Task.FromResult(MeterResult.NotEnded);
        }

        if (!Metered.Add(sessionId))
        {
            return Task.FromResult(new MeterResult(MeterOutcome.AlreadyMetered, minutes, Month));
        }

        Month = Month with { Minutes = Month.Minutes + minutes };
        return Task.FromResult(new MeterResult(MeterOutcome.Metered, minutes, Month));
    }

    public Task<bool> ClaimAlertAsync(Guid tenantId, DateOnly month, UsageAlertLevel level, CancellationToken ct)
    {
        var free = level == UsageAlertLevel.Warning ? Month.Alert80SentAt is null : Month.Alert100SentAt is null;
        Month = level == UsageAlertLevel.Warning
            ? Month with { Alert80SentAt = DateTimeOffset.UnixEpoch }
            : Month with { Alert100SentAt = DateTimeOffset.UnixEpoch };
        return Task.FromResult(free);
    }

    public Task ReleaseAlertAsync(Guid tenantId, DateOnly month, UsageAlertLevel level, CancellationToken ct)
    {
        Released.Add(level);
        Month = level == UsageAlertLevel.Warning ? Month with { Alert80SentAt = null } : Month with { Alert100SentAt = null };
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> AlertRecipientsAsync(Guid tenantId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([.. Recipients]);
}
