using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Shared.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DemoAgent.Core.Api.Audit;

/// <summary>
/// The config-change audit log (ADR 0045): before every save made in an admin user's request (a token with an admin
/// role), adds the entries of <see cref="ConfigChangeCollector"/> to the same save, so a change and its audit entry
/// commit together or not at all. Saves outside a request (seeding, background jobs) and calls by workers or anonymous
/// visitors are not admin writes and are not audited here.
/// </summary>
internal sealed class ConfigAuditInterceptor(IHttpContextAccessor accessor, TimeProvider clock) : SaveChangesInterceptor
{
    internal const string ActorItem = "demoagent.audit.actor";

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is DemoAgentDb db && AdminRequest() is { } http)
        {
            db.ChangeTracker.DetectChanges();
            if (HasAuditedChanges(db))
            {
                Add(db, http, ResolveActor(http, () => Lookup(db, http).FirstOrDefault()));
            }
        }

        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (eventData.Context is DemoAgentDb db && AdminRequest() is { } http)
        {
            db.ChangeTracker.DetectChanges();
            if (HasAuditedChanges(db))
            {
                Guid? actor = http.Items.TryGetValue(ActorItem, out var cached) ? (Guid?)cached
                    : await Lookup(db, http).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                Add(db, http, ResolveActor(http, () => actor));
            }
        }

        return result;
    }

    /// <summary>The current request when its user holds an admin role (viewer and up); else null.</summary>
    private HttpContext? AdminRequest()
    {
        var http = accessor.HttpContext;
        return http?.User.Identity?.IsAuthenticated == true && Roles.AtLeast(Roles.Viewer).Any(http.User.IsInRole) ? http : null;
    }

    private static bool HasAuditedChanges(DemoAgentDb db) => db.ChangeTracker.Entries().Any(e =>
        e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted && AuditedEntities.For(e.Metadata.ClrType) is not null);

    private static IQueryable<Guid?> Lookup(DemoAgentDb db, HttpContext http)
    {
        var subject = http.User.FindFirst("sub")?.Value ?? string.Empty;
        return db.Users.AsNoTracking().Where(u => subject != string.Empty && u.SsoSubject == subject).Select(u => (Guid?)u.Id);
    }

    private static Guid? ResolveActor(HttpContext http, Func<Guid?> lookup)
    {
        if (http.Items.TryGetValue(ActorItem, out var cached))
        {
            return (Guid?)cached;
        }

        var actor = lookup();
        http.Items[ActorItem] = actor;
        return actor;
    }

    private void Add(DemoAgentDb db, HttpContext http, Guid? actor)
    {
        var ipHash = http.RequestServices.GetService<IpHasher>()?.Hash(http.Connection.RemoteIpAddress);
        var entries = ConfigChangeCollector.Collect(db.ChangeTracker.Entries().ToList(), actor, ipHash, clock.GetUtcNow());
        db.AuditLog.AddRange(entries);
    }
}
