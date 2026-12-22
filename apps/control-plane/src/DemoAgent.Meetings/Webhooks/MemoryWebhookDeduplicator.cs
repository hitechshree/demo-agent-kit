using System.Collections.Concurrent;

namespace DemoAgent.Meetings.Webhooks;

/// <summary>Single-instance deduplication for local/dev/test without REDIS_URL.</summary>
public sealed class MemoryWebhookDeduplicator(TimeProvider clock) : IWebhookDeduplicator
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new(StringComparer.Ordinal);

    public Task<bool> TryBeginAsync(string eventId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var (key, at) in _seen)
        {
            if (now - at > IWebhookDeduplicator.Window)
            {
                _seen.TryRemove(key, out _);
            }
        }

        return Task.FromResult(_seen.TryAdd(eventId, now));
    }

    public Task ForgetAsync(string eventId, CancellationToken ct)
    {
        _seen.TryRemove(eventId, out _);
        return Task.CompletedTask;
    }
}
