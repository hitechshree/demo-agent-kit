using DemoAgent.Meetings.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DemoAgent.Meetings.EntryPoints;

/// <summary>
/// The agent's invite address for the current tenant: the address set in the admin console, else
/// <c>demo@&lt;tenant-slug&gt;.&lt;MEETING_AGENT_EMAIL_DOMAIN&gt;</c>, else none (ADR 0034).
/// </summary>
public sealed class AgentAddress(MeetingsDb db, IOptions<MeetingsOptions> options)
{
    public async Task<string?> ResolveAsync(Guid tenantId, CancellationToken ct)
    {
        var custom = await db.EntrySettings.AsNoTracking().Where(s => s.TenantId == tenantId).Select(s => s.AgentAddress)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return custom ?? await DefaultAsync(tenantId, ct).ConfigureAwait(false);
    }

    public async Task<string?> DefaultAsync(Guid tenantId, CancellationToken ct)
    {
        var domain = options.Value.MeetingAgentEmailDomain?.Trim().Trim('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(domain))
        {
            return null;
        }

        var slug = await new CoreRecords(db).TenantSlugAsync(tenantId, ct).ConfigureAwait(false);
        return $"demo@{slug}.{domain}";
    }
}
