using System.Collections.Concurrent;

namespace DemoAgent.Gateway.RateLimiting;

/// <summary>
/// Process-local sliding window: the limiter of local, dev and test (one Gateway, no Redis) and the per-instance
/// fallback while Redis is unreachable. Production shares counts through <see cref="RedisSlidingWindowLimiter"/>.
/// Each key keeps its own window, so the periodic sweep never cuts a long window short.
/// </summary>
public sealed class InMemorySlidingWindowLimiter(TimeProvider clock) : ISlidingWindowLimiter
{
    private const int SweepEvery = 1024;
    private readonly ConcurrentDictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private int _hits;

    public int KeyCount => _windows.Count;

    public Task<RateLimitDecision> HitAsync(string key, int limit, TimeSpan window, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var now = clock.GetUtcNow();
        RateLimitDecision? decision = null;
        while (decision is null)
        {
            var entry = _windows.GetOrAdd(key, _ => new Window(window));
            lock (entry)
            {
                // A sweep may have removed this entry between GetOrAdd and the lock: take the live one instead.
                if (!entry.Removed)
                {
                    decision = entry.Hit(now, limit, window);
                }
            }
        }

        if (Interlocked.Increment(ref _hits) % SweepEvery == 0)
        {
            Sweep(now);
        }

        return Task.FromResult(decision);
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var (key, entry) in _windows)
        {
            lock (entry)
            {
                entry.Drop(now - entry.Length);
                if (entry.Hits.Count == 0)
                {
                    entry.Removed = true;
                    _windows.TryRemove(new KeyValuePair<string, Window>(key, entry));
                }
            }
        }
    }

    private sealed class Window(TimeSpan length)
    {
        public TimeSpan Length { get; private set; } = length;

        public bool Removed { get; set; }

        public Queue<DateTimeOffset> Hits { get; } = new();

        public RateLimitDecision Hit(DateTimeOffset now, int limit, TimeSpan window)
        {
            Length = window > Length ? window : Length;
            Drop(now - window);
            if (Hits.Count < limit)
            {
                Hits.Enqueue(now);
                return new RateLimitDecision(true, Hits.Count, TimeSpan.Zero);
            }

            return new RateLimitDecision(false, Hits.Count, Hits.Peek() + window - now);
        }

        public void Drop(DateTimeOffset before)
        {
            while (Hits.Count > 0 && Hits.Peek() <= before)
            {
                Hits.Dequeue();
            }
        }
    }
}
