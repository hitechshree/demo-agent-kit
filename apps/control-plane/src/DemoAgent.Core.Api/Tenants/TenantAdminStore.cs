using System.Security.Cryptography;
using System.Text.Json;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using Npgsql;

namespace DemoAgent.Core.Api.Tenants;

/// <summary>
/// Tenant rows for the ops API (ADR 0041), as demoagent_ops: the app role may not insert tenants or change plan, quota
/// or status (ADR 0011). The tenant id always comes from the route (hard rule 7). Every write adds an audit_log row in
/// the tenant, in the same transaction, naming the operator's IdP subject (operators have no user row there).
/// </summary>
public sealed class TenantAdminStore(OpsDataSource ops, TimeProvider clock)
{
    private const string Columns = """
        id, name, slug, plan, region, monthly_minutes_allowance, hard_stop_at_allowance, status, suspended_at, widget_key,
        created_at, updated_at
        """;

    private static readonly JsonSerializerOptions AuditJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    /// <summary>Creates the tenant and invites its first owner. Returns the tenant and the owner's user id.</summary>
    public async Task<(TenantRecord Tenant, Guid OwnerUserId)> CreateAsync(TenantDraft draft, OwnerInvite owner, string opsSubject,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(owner);
        var id = Guid.CreateVersion7();
        var ownerId = Guid.CreateVersion7();
        var now = clock.GetUtcNow();
        var connection = await ops.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                await using (var insert = new NpgsqlCommand("""
                    INSERT INTO core.tenants (id, name, slug, plan, region, monthly_minutes_allowance, hard_stop_at_allowance,
                      allowed_widget_origins, widget_key, status, created_at, updated_at)
                    VALUES (@id, @name, @slug, @plan, @region, @allowance, @hard_stop, @origins, @widget_key, 'active', @now, @now)
                    """, connection, tx))
                {
                    insert.Parameters.AddWithValue("id", id);
                    insert.Parameters.AddWithValue("name", draft.Name);
                    insert.Parameters.AddWithValue("slug", draft.Slug);
                    insert.Parameters.AddWithValue("plan", draft.Plan);
                    insert.Parameters.AddWithValue("region", draft.Region);
                    insert.Parameters.Add(new NpgsqlParameter<int?>("allowance", draft.MonthlyMinutesAllowance));
                    insert.Parameters.AddWithValue("hard_stop", draft.HardStopAtAllowance);
                    insert.Parameters.AddWithValue("origins", draft.AllowedWidgetOrigins.ToArray());
                    insert.Parameters.AddWithValue("widget_key", NewWidgetKey());
                    insert.Parameters.AddWithValue("now", now);
                    await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var user = new NpgsqlCommand("""
                    INSERT INTO core.users (id, tenant_id, email, display_name, role, status, invited_at, created_at)
                    VALUES (@id, @tenant, @email, @name, 'owner', 'invited', @now, @now)
                    """, connection, tx))
                {
                    user.Parameters.AddWithValue("id", ownerId);
                    user.Parameters.AddWithValue("tenant", id);
                    user.Parameters.AddWithValue("email", owner.Email);
                    user.Parameters.AddWithValue("name", owner.DisplayName);
                    user.Parameters.AddWithValue("now", now);
                    await user.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await AuditAsync(connection, tx, id, "tenant.created", "tenant", id, null,
                    new { draft.Plan, draft.Region, draft.MonthlyMinutesAllowance, OpsSubject = opsSubject }, ct).ConfigureAwait(false);
                await AuditAsync(connection, tx, id, "user.invited", "user", ownerId, null,
                    new { Role = Auth.Roles.Owner, OpsSubject = opsSubject }, ct).ConfigureAwait(false);
                var tenant = await ReadAsync(connection, tx, id, forUpdate: false, ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return (tenant!, ownerId);
            }
        }
    }

    public async Task<TenantRecord?> GetAsync(Guid tenantId, CancellationToken ct)
    {
        var connection = await ops.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            return await ReadAsync(connection, null, tenantId, forUpdate: false, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Changes the plan and allowance (null = the plan's); null when the tenant does not exist.</summary>
    public Task<TenantRecord?> ChangePlanAsync(Guid tenantId, PlanChange change, string opsSubject, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        return UpdateAsync(tenantId, "tenant.plan_changed", """
            UPDATE core.tenants SET plan = @plan,
              monthly_minutes_allowance = @allowance,
              hard_stop_at_allowance = COALESCE(@hard_stop, hard_stop_at_allowance), updated_at = @now
            WHERE id = @id
            """, command =>
        {
            command.Parameters.AddWithValue("plan", change.Plan);
            command.Parameters.Add(new NpgsqlParameter<int?>("allowance", change.MonthlyMinutesAllowance));
            command.Parameters.Add(new NpgsqlParameter<bool?>("hard_stop", change.HardStopAtAllowance));
        }, opsSubject, null, ct);
    }

    /// <summary>Suspends or reactivates the tenant (idempotent); null when the tenant does not exist.</summary>
    public Task<TenantRecord?> SetStatusAsync(Guid tenantId, bool suspend, string? reason, string opsSubject, CancellationToken ct) =>
        UpdateAsync(tenantId, suspend ? "tenant.suspended" : "tenant.reactivated", """
            UPDATE core.tenants SET status = @status,
              suspended_at = CASE WHEN @status = 'suspended' THEN COALESCE(suspended_at, @now) ELSE NULL END, updated_at = @now
            WHERE id = @id
            """, command => command.Parameters.AddWithValue("status", suspend ? TenantStatuses.Suspended : TenantStatuses.Active),
            opsSubject, reason, ct);

    private async Task<TenantRecord?> UpdateAsync(Guid tenantId, string action, string sql, Action<NpgsqlCommand> bind,
        string opsSubject, string? reason, CancellationToken ct)
    {
        var connection = await ops.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                var before = await ReadAsync(connection, tx, tenantId, forUpdate: true, ct).ConfigureAwait(false);
                if (before is null)
                {
                    return null;
                }

                await using (var update = new NpgsqlCommand(sql, connection, tx))
                {
                    update.Parameters.AddWithValue("id", tenantId);
                    update.Parameters.AddWithValue("now", clock.GetUtcNow());
                    bind(update);
                    await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var after = (await ReadAsync(connection, tx, tenantId, forUpdate: false, ct).ConfigureAwait(false))!;
                await AuditAsync(connection, tx, tenantId, action, "tenant", tenantId, AuditView(before, null, null),
                    AuditView(after, opsSubject, reason), ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return after;
            }
        }
    }

    private static object AuditView(TenantRecord t, string? opsSubject, string? reason) =>
        new { t.Plan, t.MonthlyMinutesAllowance, t.HardStopAtAllowance, t.Status, OpsSubject = opsSubject, Reason = reason };

    private static async Task<TenantRecord?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? tx, Guid id, bool forUpdate,
        CancellationToken ct)
    {
        var command = new NpgsqlCommand($"SELECT {Columns} FROM core.tenants WHERE id = @id{(forUpdate ? " FOR UPDATE" : "")}",
            connection, tx);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("id", id);
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return null;
                }

                return new TenantRecord(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.GetBoolean(6), reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8), reader.IsDBNull(9) ? null : reader.GetString(9),
                    reader.GetFieldValue<DateTimeOffset>(10), reader.GetFieldValue<DateTimeOffset>(11));
            }
        }
    }

    private async Task AuditAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid tenantId, string action, string entityType,
        Guid entityId, object? before, object? after, CancellationToken ct)
    {
        var command = new NpgsqlCommand("""
            INSERT INTO core.audit_log (id, tenant_id, actor_user_id, action, entity_type, entity_id, before, after, at)
            VALUES (@id, @tenant, NULL, @action, @entity_type, @entity_id, @before::jsonb, @after::jsonb, @at)
            """, connection, tx);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("id", Guid.CreateVersion7());
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("action", action);
            command.Parameters.AddWithValue("entity_type", entityType);
            command.Parameters.AddWithValue("entity_id", entityId);
            command.Parameters.AddWithValue("before", before is null ? DBNull.Value : JsonSerializer.Serialize(before, AuditJson));
            command.Parameters.AddWithValue("after", after is null ? DBNull.Value : JsonSerializer.Serialize(after, AuditJson));
            command.Parameters.AddWithValue("at", clock.GetUtcNow());
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>A publishable widget key (public by design, ADR 0012): <c>pk_live_</c> + 24 random hex characters.</summary>
    public static string NewWidgetKey() => "pk_live_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
}
