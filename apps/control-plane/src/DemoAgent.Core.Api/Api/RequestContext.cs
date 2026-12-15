using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace DemoAgent.Core.Api.Api;

/// <summary>Per-request helpers: the calling user and audit entries (written in the caller's transaction).</summary>
internal static class RequestContext
{
    private static readonly JsonSerializerOptions AuditJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <summary>The admin user behind the token (matched on <c>users.sso_subject</c>), or null.</summary>
    public static async Task<Guid?> CurrentUserIdAsync(this HttpContext http, DemoAgentDb db, CancellationToken ct)
    {
        var subject = http.User.FindFirst("sub")?.Value;
        if (string.IsNullOrEmpty(subject))
        {
            return null;
        }

        return await db.Users.Where(u => u.SsoSubject == subject).Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Adds an audit_log row to the change tracker; the caller's SaveChanges writes it.</summary>
    public static async Task AuditAsync(this HttpContext http, DemoAgentDb db, Guid tenantId, string action,
        string entityType, Guid? entityId, object? before, object? after, CancellationToken ct)
    {
        db.AuditLog.Add(new AuditLogEntry
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ActorUserId = await http.CurrentUserIdAsync(db, ct).ConfigureAwait(false),
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            Before = before is null ? null : JsonSerializer.SerializeToDocument(before, AuditJson),
            After = after is null ? null : JsonSerializer.SerializeToDocument(after, AuditJson),
            At = DateTimeOffset.UtcNow,
        });
    }
}
