using Npgsql;

namespace DemoAgent.Ingestion.Data;

/// <summary>One transaction with <c>app.tenant_id</c> set locally first, so RLS applies and the pool keeps no tenant.</summary>
internal static class TenantTransaction
{
    public static async Task<T> RunAsync<T>(NpgsqlDataSource dataSource, Guid tenantId,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken ct)
    {
        var connection = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                await using (var tenant = new NpgsqlCommand("SELECT set_config('app.tenant_id', @tenant, true)", connection, tx))
                {
                    tenant.Parameters.AddWithValue("tenant", tenantId.ToString());
                    await tenant.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var result = await work(connection, tx).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return result;
            }
        }
    }
}
