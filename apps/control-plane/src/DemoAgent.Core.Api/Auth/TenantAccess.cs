using System.Collections.Concurrent;
using DemoAgent.Core.Api.Data;

namespace DemoAgent.Core.Api.Auth;

/// <summary>What the database says about a signed-in caller: the tenant's status and the caller's user row.</summary>
public sealed record TenantAccessInfo(string? TenantStatus, string? UserRole, string? UserStatus);

/// <summary>
/// Tenant status and user membership for signed-in calls (ADR 0041), read as demoagent_ops (one indexed query) and
/// cached for <see cref="Ttl"/> per tenant and subject. Writes through this instance invalidate the tenant at once;
/// other replicas see a change within the TTL. The cache holds at most <see cref="MaxEntries"/> entries: when full it
/// drops expired entries, then the ones closest to expiry, so memory stays bounded however many tenants sign in.
/// An evicted entry is simply read again from the database, so eviction never weakens a suspension.
/// </summary>
public sealed class TenantAccess
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    /// <summary>Default bound on cached (tenant, subject) entries.</summary>
    public const int MaxEntries = 10_000;

    /// <summary>When the cache is full, eviction frees this share of the bound at once, so it runs rarely.</summary>
    private const int EvictionFractionDivisor = 10;

    private readonly ConcurrentDictionary<(Guid Tenant, string Subject), (TenantAccessInfo Info, DateTimeOffset Expires)> _cache = new();
    private readonly Lock _evictionLock = new();
    private readonly TimeProvider _clock;
    private readonly int _maxEntries;
    private readonly Func<Guid, string, CancellationToken, Task<TenantAccessInfo>> _load;

    public TenantAccess(OpsDataSource ops, TimeProvider clock)
        : this(clock, MaxEntries, (tenant, subject, ct) => LoadAsync(ops, tenant, subject, ct))
    {
        ArgumentNullException.ThrowIfNull(ops);
    }

    internal TenantAccess(TimeProvider clock, int maxEntries, Func<Guid, string, CancellationToken, Task<TenantAccessInfo>> load)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(load);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        _clock = clock;
        _maxEntries = maxEntries;
        _load = load;
    }

    /// <summary>Number of cached entries (for tests and diagnostics).</summary>
    internal int Count => _cache.Count;

    public async Task<TenantAccessInfo> GetAsync(Guid tenantId, string subject, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var now = _clock.GetUtcNow();
        if (_cache.TryGetValue((tenantId, subject), out var hit) && hit.Expires > now)
        {
            return hit.Info;
        }

        var info = await _load(tenantId, subject, ct).ConfigureAwait(false);
        if (_cache.Count >= _maxEntries && !_cache.ContainsKey((tenantId, subject)))
        {
            Evict(now);
        }

        _cache[(tenantId, subject)] = (info, now + Ttl);
        return info;
    }

    /// <summary>Forgets every cached entry of the tenant (after a status, role or membership change).</summary>
    public void Invalidate(Guid tenantId)
    {
        foreach (var key in _cache.Keys.Where(k => k.Tenant == tenantId))
        {
            _cache.TryRemove(key, out _);
        }
    }

    /// <summary>Drops expired entries; if that is not enough, drops the entries closest to expiry (the oldest).</summary>
    private void Evict(DateTimeOffset now)
    {
        lock (_evictionLock)
        {
            if (_cache.Count < _maxEntries)
            {
                return;
            }

            var snapshot = _cache.ToArray();
            foreach (var entry in snapshot.Where(e => e.Value.Expires <= now))
            {
                _cache.TryRemove(entry);
            }

            var target = _maxEntries - Math.Max(1, _maxEntries / EvictionFractionDivisor);
            var excess = _cache.Count - target;
            if (excess <= 0)
            {
                return;
            }

            foreach (var entry in snapshot.Where(e => e.Value.Expires > now).OrderBy(e => e.Value.Expires).Take(excess))
            {
                _cache.TryRemove(entry);
            }
        }
    }

    private static async Task<TenantAccessInfo> LoadAsync(OpsDataSource ops, Guid tenantId, string subject, CancellationToken ct)
    {
        var command = ops.CreateCommand("""
            SELECT t.status, u.role, u.status
            FROM core.tenants t
            LEFT JOIN core.users u ON u.tenant_id = t.id AND u.sso_subject = @subject
            WHERE t.id = @tenant
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("subject", subject);
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return new TenantAccessInfo(null, null, null);
                }

                return new TenantAccessInfo(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2));
            }
        }
    }
}
