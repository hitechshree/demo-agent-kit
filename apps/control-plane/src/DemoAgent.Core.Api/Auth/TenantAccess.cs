using System.Collections.Concurrent;
using DemoAgent.Core.Api.Data;

namespace DemoAgent.Core.Api.Auth;

/// <summary>What the database says about a signed-in caller: the tenant's status and the caller's user row.</summary>
public sealed record TenantAccessInfo(string? TenantStatus, string? UserRole, string? UserStatus);

/// <summary>
/// Tenant status and user membership for signed-in calls (ADR 0041), read as demoagent_ops (one indexed query) and
/// cached for <see cref="Ttl"/> per tenant and subject. Writes through this instance invalidate the tenant at once;
/// other replicas see a change within the TTL.
/// </summary>
public sealed class TenantAccess(OpsDataSource ops, TimeProvider clock)
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<(Guid Tenant, string Subject), (TenantAccessInfo Info, DateTimeOffset Expires)> _cache = new();

    public async Task<TenantAccessInfo> GetAsync(Guid tenantId, string subject, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var now = clock.GetUtcNow();
        if (_cache.TryGetValue((tenantId, subject), out var hit) && hit.Expires > now)
        {
            return hit.Info;
        }

        var info = await LoadAsync(tenantId, subject, ct).ConfigureAwait(false);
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

    private async Task<TenantAccessInfo> LoadAsync(Guid tenantId, string subject, CancellationToken ct)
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
