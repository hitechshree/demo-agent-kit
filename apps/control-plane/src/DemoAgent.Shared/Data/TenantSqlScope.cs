using Npgsql;

namespace DemoAgent.Shared.Data;

/// <summary>
/// One connection and transaction as the app role with <c>app.tenant_id</c> set locally, for services that use plain
/// parameterized SQL instead of EF (ADR 0019, 0026). Row-level security limits every statement to that tenant; without
/// a tenant every policy fails (fail closed).
/// </summary>
public sealed class TenantSqlScope : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;

    private TenantSqlScope(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    public static async Task<TenantSqlScope> OpenAsync(NpgsqlDataSource dataSource, Guid tenantId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A tenant is required.", nameof(tenantId));
        }

        var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            var scope = new TenantSqlScope(connection, transaction);
            await using var cmd = scope.Command(
                $"SELECT set_config('{TenantConnectionInterceptor.SettingName}', $1, true)", tenantId.ToString("D"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return scope;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A positional-parameter command (<c>$1</c>, <c>$2</c>, ...); null values are sent as SQL NULL.</summary>
    public NpgsqlCommand Command(string sql, params object?[] parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
#pragma warning disable CA2100 // SQL text is a constant in every caller; values are parameters.
        var cmd = new NpgsqlCommand(sql, _connection, _transaction);
#pragma warning restore CA2100
        foreach (var p in parameters)
        {
            cmd.Parameters.Add(p as NpgsqlParameter ?? new NpgsqlParameter { Value = p ?? DBNull.Value });
        }

        return cmd;
    }

    public Task CommitAsync(CancellationToken ct) => _transaction.CommitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync().ConfigureAwait(false);
        await _connection.DisposeAsync().ConfigureAwait(false);
    }
}
