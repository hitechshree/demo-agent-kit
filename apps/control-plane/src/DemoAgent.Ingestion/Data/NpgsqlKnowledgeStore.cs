using Npgsql;
using Pgvector;

namespace DemoAgent.Ingestion.Data;

/// <summary>
/// <see cref="IKnowledgeStore"/> on PostgreSQL with the app role (POSTGRES_CONNECTION, RLS applies). Each call is one
/// transaction that first sets <c>app.tenant_id</c> locally, so a pooled connection never keeps a tenant.
/// </summary>
internal sealed class NpgsqlKnowledgeStore(NpgsqlDataSource dataSource) : IKnowledgeStore
{
    public const int MaxErrorLength = 500;
    private const int InsertBatch = 100;

    public Task<SourceRecord?> ClaimAsync(Guid tenantId, Guid sourceId, CancellationToken ct) =>
        InTenantAsync(tenantId, async (connection, tx) =>
        {
            await using var command = new NpgsqlCommand("""
                UPDATE knowledge.sources SET status = 'ingesting', last_error = NULL, ingesting_since = now()
                WHERE id = @id AND status IN ('pending', 'ingesting')
                RETURNING id, tenant_id, type, uri, title, include_globs, exclude_globs, max_pages
                """, connection, tx);
            command.Parameters.AddWithValue("id", sourceId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            return new SourceRecord(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetFieldValue<string[]>(5),
                reader.GetFieldValue<string[]>(6), reader.GetInt32(7));
        }, ct);

    public Task<IReadOnlySet<string>> ExistingHashesAsync(Guid tenantId, Guid sourceId, CancellationToken ct) =>
        InTenantAsync<IReadOnlySet<string>>(tenantId, async (connection, tx) =>
        {
            await using var command = new NpgsqlCommand(
                "SELECT content_hash FROM knowledge.chunks WHERE source_id = @id", connection, tx);
            command.Parameters.AddWithValue("id", sourceId);
            var hashes = new HashSet<string>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                hashes.Add(reader.GetString(0));
            }

            return hashes;
        }, ct);

    public Task<int?> ReplaceAsync(Guid tenantId, Guid sourceId, IReadOnlyCollection<string> keep,
        IReadOnlyList<NewChunk> added, CancellationToken ct) =>
        InTenantAsync<int?>(tenantId, async (connection, tx) =>
        {
            // Lock the source row: a concurrent delete waits for this transaction instead of breaking the inserts.
            await using (var exists = new NpgsqlCommand(
                "SELECT 1 FROM knowledge.sources WHERE id = @id FOR UPDATE", connection, tx))
            {
                exists.Parameters.AddWithValue("id", sourceId);
                if (await exists.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
                {
                    return null;
                }
            }

            await using (var delete = new NpgsqlCommand(
                "DELETE FROM knowledge.chunks WHERE source_id = @id AND NOT (content_hash = ANY(@keep))", connection, tx))
            {
                delete.Parameters.AddWithValue("id", sourceId);
                delete.Parameters.AddWithValue("keep", keep.ToArray());
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (var batch in added.Chunk(InsertBatch))
            {
                await InsertAsync(connection, tx, tenantId, sourceId, batch, ct).ConfigureAwait(false);
            }

            await using var update = new NpgsqlCommand("""
                UPDATE knowledge.sources
                SET status = 'ready', last_error = NULL, last_ingested_at = now(), ingesting_since = NULL, ingest_retries = 0,
                    chunk_count = (SELECT count(*) FROM knowledge.chunks WHERE source_id = @id)
                WHERE id = @id
                RETURNING chunk_count
                """, connection, tx);
            update.Parameters.AddWithValue("id", sourceId);
            return await update.ExecuteScalarAsync(ct).ConfigureAwait(false) is int count ? count : null;
        }, ct);

    public Task FailAsync(Guid tenantId, Guid sourceId, string error, CancellationToken ct) =>
        InTenantAsync<object?>(tenantId, async (connection, tx) =>
        {
            await using var command = new NpgsqlCommand(
                "UPDATE knowledge.sources SET status = 'error', last_error = @error, ingesting_since = NULL WHERE id = @id",
                connection, tx);
            command.Parameters.AddWithValue("id", sourceId);
            command.Parameters.AddWithValue("error", error.Length > MaxErrorLength ? error[..MaxErrorLength] : error);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return null;
        }, ct);

    public Task<StuckOutcome> ResetStuckAsync(Guid tenantId, Guid sourceId, DateTimeOffset stuckBefore, int maxRetries,
        string error, CancellationToken ct) =>
        InTenantAsync(tenantId, async (connection, tx) =>
        {
            // Conditional on the row still being stuck: a run that (re)claimed it meanwhile has a newer ingesting_since.
            await using var command = new NpgsqlCommand("""
                UPDATE knowledge.sources SET
                  status = CASE WHEN ingest_retries >= @max THEN 'error' ELSE 'pending' END,
                  last_error = CASE WHEN ingest_retries >= @max THEN @error ELSE NULL END,
                  ingest_retries = CASE WHEN ingest_retries >= @max THEN ingest_retries ELSE ingest_retries + 1 END,
                  ingesting_since = NULL
                WHERE id = @id AND status = 'ingesting' AND (ingesting_since IS NULL OR ingesting_since <= @before)
                RETURNING status
                """, connection, tx);
            command.Parameters.AddWithValue("id", sourceId);
            command.Parameters.AddWithValue("before", stuckBefore);
            command.Parameters.AddWithValue("max", maxRetries);
            command.Parameters.AddWithValue("error", error.Length > MaxErrorLength ? error[..MaxErrorLength] : error);
            return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) switch
            {
                "pending" => StuckOutcome.Requeued,
                "error" => StuckOutcome.Failed,
                _ => StuckOutcome.Skipped,
            };
        }, ct);

    public Task RestoreStuckAsync(Guid tenantId, Guid sourceId, DateTimeOffset stuckSince, CancellationToken ct) =>
        InTenantAsync<object?>(tenantId, async (connection, tx) =>
        {
            await using var command = new NpgsqlCommand("""
                UPDATE knowledge.sources
                SET status = 'ingesting', ingesting_since = @since, ingest_retries = greatest(ingest_retries - 1, 0)
                WHERE id = @id AND status = 'pending'
                """, connection, tx);
            command.Parameters.AddWithValue("id", sourceId);
            command.Parameters.AddWithValue("since", stuckSince);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return null;
        }, ct);

    private static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid tenantId, Guid sourceId,
        NewChunk[] chunks, CancellationToken ct)
    {
        await using var batch = new NpgsqlBatch(connection, tx);
        foreach (var item in chunks)
        {
            var command = new NpgsqlBatchCommand("""
                INSERT INTO knowledge.chunks
                  (id, tenant_id, source_id, doc_uri, doc_title, heading_path, text, token_count, language, embedding, content_hash)
                VALUES (@id, @tenant, @source, @uri, @title, @headings, @text, @tokens, @language, @embedding, @hash)
                ON CONFLICT (source_id, content_hash) DO NOTHING
                """);
            var c = item.Chunk;
            command.Parameters.AddWithValue("id", Guid.CreateVersion7());
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("source", sourceId);
            command.Parameters.AddWithValue("uri", c.DocUri);
            command.Parameters.AddWithValue("title", (object?)c.DocTitle ?? DBNull.Value);
            command.Parameters.AddWithValue("headings", c.HeadingPath.ToArray());
            command.Parameters.AddWithValue("text", c.Text);
            command.Parameters.AddWithValue("tokens", c.TokenCount);
            command.Parameters.AddWithValue("language", (object?)c.Language ?? DBNull.Value);
            command.Parameters.AddWithValue("embedding", new Vector(item.Embedding));
            command.Parameters.AddWithValue("hash", c.ContentHash);
            batch.BatchCommands.Add(command);
        }

        await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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
