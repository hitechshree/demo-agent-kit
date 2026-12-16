using Npgsql;

namespace DemoAgent.Ingestion.Data;

/// <summary>
/// <see cref="IStuckSourceFinder"/> on the demoagent_ops connection (POSTGRES_OPS_CONNECTION, BYPASSRLS), as the
/// Meetings sweeps do (ADR 0024). One read-only statement; tenant ids come from the rows, never from input. Owns the
/// ops connection pool.
/// </summary>
internal sealed class NpgsqlStuckSourceFinder(NpgsqlDataSource ops) : IStuckSourceFinder, IAsyncDisposable
{
    public ValueTask DisposeAsync() => ops.DisposeAsync();

    public async Task<IReadOnlyList<StuckSource>> FindAsync(DateTimeOffset stuckBefore, int limit, CancellationToken ct)
    {
        await using var command = ops.CreateCommand("""
            SELECT tenant_id, id FROM knowledge.sources
            WHERE status = 'ingesting' AND (ingesting_since IS NULL OR ingesting_since <= $1)
            ORDER BY ingesting_since NULLS FIRST LIMIT $2
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = stuckBefore });
        command.Parameters.Add(new NpgsqlParameter { Value = limit });
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var sources = new List<StuckSource>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            sources.Add(new StuckSource(reader.GetGuid(0), reader.GetGuid(1)));
        }

        return sources;
    }
}
