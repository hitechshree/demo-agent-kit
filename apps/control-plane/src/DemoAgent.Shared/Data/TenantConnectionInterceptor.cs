using System.Data.Common;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DemoAgent.Shared.Data;

/// <summary>
/// Sets <c>app.tenant_id</c> on every connection EF Core opens, so row-level security policies see the current
/// tenant for every statement (inside or outside an explicit transaction). With no tenant the setting is empty and
/// any query on a tenant table fails with an invalid-uuid error: fail closed. Npgsql resets session state when a
/// connection returns to the pool, so a tenant never carries over to another scope (ADR 0011).
/// </summary>
public sealed class TenantConnectionInterceptor(ITenantContext tenant) : DbConnectionInterceptor
{
    /// <summary>The PostgreSQL setting read by the RLS policies.</summary>
    public const string SettingName = "app.tenant_id";

    /// <inheritdoc />
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var command = CreateCommand(connection);
        command.ExecuteNonQuery();
    }

    /// <inheritdoc />
    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var command = CreateCommand(connection);
        await using (command.ConfigureAwait(false))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private DbCommand CreateCommand(DbConnection connection)
    {
        var command = connection.CreateCommand();
        command.CommandText = $"SELECT set_config('{SettingName}', @tenant, false)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "tenant";
        parameter.Value = tenant.TenantId?.ToString() ?? string.Empty;
        command.Parameters.Add(parameter);
        return command;
    }
}
