using System.Collections.Concurrent;

namespace DemoAgent.Meetings.EntryPoints.Widget;

/// <summary>Single-instance quota for local/dev/test without REDIS_URL.</summary>
public sealed class MemoryVisitorDailyQuota(TimeProvider clock) : IVisitorDailyQuota
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _taken = new(StringComparer.Ordinal);

    public Task<TimeSpan?> TryTakeAsync(string key, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var (k, at) in _taken)
        {
            if (now - at >= IVisitorDailyQuota.Window)
            {
                _taken.TryRemove(k, out _);
            }
        }

        if (_taken.TryAdd(key, now))
        {
            return Task.FromResult<TimeSpan?>(null);
        }

        var since = _taken.TryGetValue(key, out var taken) ? now - taken : TimeSpan.Zero;
        return Task.FromResult<TimeSpan?>(IVisitorDailyQuota.Window - since);
    }

    public Task ReleaseAsync(string key, CancellationToken ct)
    {
        _taken.TryRemove(key, out _);
        return Task.CompletedTask;
    }
}
