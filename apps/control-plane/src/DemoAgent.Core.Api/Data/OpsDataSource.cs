using Microsoft.Extensions.Options;
using Npgsql;

namespace DemoAgent.Core.Api.Data;

/// <summary>
/// The demoagent_ops (BYPASSRLS) connection pool, created on first use. Only for code that must work across tenants or
/// before a tenant exists: partition maintenance, tenant provisioning and the ops tenant API (ADR 0041). Every query through it is code-reviewed.
/// </summary>
public sealed class OpsDataSource : IAsyncDisposable
{
    private readonly Lazy<NpgsqlDataSource> _dataSource;

    public OpsDataSource(IOptions<DatabaseOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var connection = options.Value.OpsConnection;
        _dataSource = new Lazy<NpgsqlDataSource>(() => DatabaseRegistration.CreateDataSource(connection));
    }

    /// <summary>A command on a pooled ops connection; the caller disposes it.</summary>
    public NpgsqlCommand CreateCommand(string sql) => _dataSource.Value.CreateCommand(sql);

    /// <summary>An open pooled ops connection, for statements that must share a transaction; the caller disposes it.</summary>
    public ValueTask<NpgsqlConnection> OpenConnectionAsync(CancellationToken ct) => _dataSource.Value.OpenConnectionAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (_dataSource.IsValueCreated)
        {
            await _dataSource.Value.DisposeAsync().ConfigureAwait(false);
        }
    }
}
