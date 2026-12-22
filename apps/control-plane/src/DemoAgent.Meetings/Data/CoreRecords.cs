using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Meetings.Data;

/// <summary>A tenant's minutes allowance inputs for the hard stop (ADR 0027); columns are snake_case (naming convention).</summary>
public sealed record TenantQuota(string Plan, int? OwnAllowance, bool HardStop, decimal MinutesUsed);

/// <summary>What the Meetings service needs from core tables, read and written under RLS (tenant from the token).</summary>
public sealed record CoreRecords(MeetingsDb Db)
{
    public async Task<bool> AppExistsAsync(Guid appId, CancellationToken ct) =>
        await Db.Database.SqlQuery<Guid>($"SELECT id AS \"Value\" FROM core.target_apps WHERE id = {appId}")
            .AnyAsync(ct).ConfigureAwait(false);

    public Task<Guid?> PublishedMapAsync(Guid appId, CancellationToken ct) =>
        Db.Database.SqlQuery<Guid?>(
                $"SELECT id AS \"Value\" FROM core.product_maps WHERE app_id = {appId} AND status = 'published'")
            .FirstOrDefaultAsync(ct);

    /// <summary>The given persona, or the tenant's first one when <paramref name="personaId"/> is null.</summary>
    public Task<Guid?> PersonaAsync(Guid? personaId, CancellationToken ct) => personaId is { } id
        ? Db.Database.SqlQuery<Guid?>($"SELECT id AS \"Value\" FROM core.personas WHERE id = {id}").FirstOrDefaultAsync(ct)
        : Db.Database.SqlQuery<Guid?>($"SELECT id AS \"Value\" FROM core.personas ORDER BY created_at, id LIMIT 1")
            .FirstOrDefaultAsync(ct);

    public Task<string> PersonaNameAsync(Guid personaId, CancellationToken ct) =>
        Db.Database.SqlQuery<string>($"SELECT name AS \"Value\" FROM core.personas WHERE id = {personaId}").SingleAsync(ct);

    public Task<string> PersonaLanguageAsync(Guid personaId, CancellationToken ct) =>
        Db.Database.SqlQuery<string>($"SELECT default_language AS \"Value\" FROM core.personas WHERE id = {personaId}")
            .SingleAsync(ct);

    public Task<bool> MeetingRecordingEnabledAsync(Guid tenantId, CancellationToken ct) =>
        Db.Database.SqlQuery<bool>($"SELECT meeting_recording_enabled AS \"Value\" FROM core.tenants WHERE id = {tenantId}")
            .SingleAsync(ct);

    /// <summary>The tenant's plan, own allowance, hard stop and the minutes metered in <paramref name="month"/> (ADR 0027).</summary>
    public Task<TenantQuota> QuotaAsync(Guid tenantId, DateOnly month, CancellationToken ct) =>
        Db.Database.SqlQuery<TenantQuota>($"""
            SELECT t.plan AS plan, t.monthly_minutes_allowance AS own_allowance, t.hard_stop_at_allowance AS hard_stop,
                   COALESCE((SELECT u.minutes FROM core.usage_monthly u WHERE u.tenant_id = t.id AND u.month = {month}), 0)
                       AS minutes_used
            FROM core.tenants t WHERE t.id = {tenantId}
            """).SingleAsync(ct);

    public Task<string> RegionAsync(Guid tenantId, CancellationToken ct) =>
        Db.Database.SqlQuery<string>($"SELECT region AS \"Value\" FROM core.tenants WHERE id = {tenantId}").SingleAsync(ct);

    public async Task<bool> UserExistsAsync(Guid userId, CancellationToken ct) =>
        await Db.Database.SqlQuery<Guid>($"SELECT id AS \"Value\" FROM core.users WHERE id = {userId}")
            .AnyAsync(ct).ConfigureAwait(false);

    /// <summary>The meeting's session, requested until the worker is assigned (channel meeting).</summary>
    public Task<int> InsertSessionAsync(Guid sessionId, Guid tenantId, Guid appId, Guid personaId, Guid mapId,
        string language, string region, CancellationToken ct) =>
        Db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.sessions (id, tenant_id, app_id, persona_id, map_version_id, channel, status, language, region)
            VALUES ({sessionId}, {tenantId}, {appId}, {personaId}, {mapId}, 'meeting', 'requested', {language}, {region})
            """, ct);

    /// <summary>Closes a session that never got a worker when its bot ends; an assigned session is the worker's.</summary>
    public Task<int> FailUnassignedSessionAsync(Guid sessionId, string endReason, DateTimeOffset at, CancellationToken ct) =>
        Db.Database.ExecuteSqlAsync($"""
            UPDATE core.sessions SET status = 'failed', end_reason = {endReason}, ended_at = {at}
            WHERE id = {sessionId} AND status = 'requested'
            """, ct);

    public Task<string> TenantSlugAsync(Guid tenantId, CancellationToken ct) =>
        Db.Database.SqlQuery<string>($"SELECT slug AS \"Value\" FROM core.tenants WHERE id = {tenantId}").SingleAsync(ct);

    /// <summary>Target apps whose name equals <paramref name="name"/>, case-insensitively (at most 2: ambiguity check).</summary>
    public async Task<IReadOnlyList<Guid>> AppsNamedAsync(string name, CancellationToken ct) =>
        await Db.Database.SqlQuery<Guid>(
                $"SELECT id AS \"Value\" FROM core.target_apps WHERE lower(name) = lower({name}) ORDER BY created_at, id LIMIT 2")
            .ToListAsync(ct).ConfigureAwait(false);

    /// <summary>The tenant's target apps (at most 2: "is there exactly one?").</summary>
    public async Task<IReadOnlyList<Guid>> SomeAppsAsync(CancellationToken ct) =>
        await Db.Database.SqlQuery<Guid>($"SELECT id AS \"Value\" FROM core.target_apps ORDER BY created_at, id LIMIT 2")
            .ToListAsync(ct).ConfigureAwait(false);

    /// <summary>The user's email (used only to compare domains; never logged).</summary>
    public Task<string?> UserEmailAsync(Guid userId, CancellationToken ct) =>
        Db.Database.SqlQuery<string?>($"SELECT email::text AS \"Value\" FROM core.users WHERE id = {userId}").FirstOrDefaultAsync(ct);
}
