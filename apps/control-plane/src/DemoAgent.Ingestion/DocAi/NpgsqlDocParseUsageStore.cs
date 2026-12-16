using Npgsql;

namespace DemoAgent.Ingestion.DocAi;

/// <summary>
/// <see cref="IDocParseUsageStore"/> on <c>core.usage_monthly</c> with the app role: one transaction per call with
/// <c>app.tenant_id</c> set locally (RLS). The reservation is a single conditional upsert, so concurrent jobs of one
/// tenant cannot exceed the cap together.
/// </summary>
internal sealed class NpgsqlDocParseUsageStore(NpgsqlDataSource dataSource, TimeProvider time) : IDocParseUsageStore
{
    public async Task<bool> TryReserveAsync(Guid tenantId, int pages, int cap, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pages);
        if (pages > cap)
        {
            return false;
        }

        return await InTenantAsync(tenantId, async (connection, tx) =>
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO core.usage_monthly AS u (tenant_id, month, doc_parse_pages) VALUES (@tenant, @month, @pages)
                ON CONFLICT (tenant_id, month) DO UPDATE SET doc_parse_pages = u.doc_parse_pages + EXCLUDED.doc_parse_pages
                  WHERE u.doc_parse_pages + EXCLUDED.doc_parse_pages <= @cap
                RETURNING doc_parse_pages
                """, connection, tx);
            Parameters(command, tenantId, pages);
            command.Parameters.AddWithValue("cap", cap);
            return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
        }, ct).ConfigureAwait(false);
    }

    public Task AddAsync(Guid tenantId, int pages, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pages);
        return InTenantAsync(tenantId, async (connection, tx) =>
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO core.usage_monthly AS u (tenant_id, month, doc_parse_pages) VALUES (@tenant, @month, @pages)
                ON CONFLICT (tenant_id, month) DO UPDATE SET doc_parse_pages = u.doc_parse_pages + EXCLUDED.doc_parse_pages
                """, connection, tx);
            Parameters(command, tenantId, pages);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    private void Parameters(NpgsqlCommand command, Guid tenantId, int pages)
    {
        var now = time.GetUtcNow();
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("month", new DateOnly(now.Year, now.Month, 1));
        command.Parameters.AddWithValue("pages", pages);
    }

    private async Task<T> InTenantAsync<T>(Guid tenantId, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work,
        CancellationToken ct)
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
