using DemoAgent.Shared.Data;
using Npgsql;

namespace DemoAgent.PostProcessing.Sessions;

/// <summary>One connection and transaction with <c>app.tenant_id</c> set locally (fail closed without it).</summary>
internal sealed class TenantScope : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;

    private TenantScope(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    public static async Task<TenantScope> OpenAsync(NpgsqlDataSource dataSource, Guid tenantId, CancellationToken ct)
    {
        var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            var scope = new TenantScope(connection, transaction);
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

    public NpgsqlCommand Command(string sql, params object[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, _connection, _transaction);
        foreach (var p in parameters)
        {
            cmd.Parameters.Add(p as NpgsqlParameter ?? new NpgsqlParameter { Value = p });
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
