using Npgsql;

namespace DemoAgent.Ingestion.Data;

/// <summary>
/// <see cref="IDeckStore"/> on PostgreSQL with the app role (RLS applies). Each call is one transaction that sets
/// <c>app.tenant_id</c> locally first (as <see cref="NpgsqlKnowledgeStore"/>).
/// </summary>
internal sealed class NpgsqlDeckStore(NpgsqlDataSource dataSource) : IDeckStore
{
    public const int MaxErrorLength = 300;

    public Task<DeckRecord?> ClaimAsync(Guid tenantId, Guid deckId, CancellationToken ct) =>
        TenantTransaction.RunAsync(dataSource, tenantId, async (connection, tx) =>
        {
            await using var command = new NpgsqlCommand("""
                UPDATE knowledge.decks SET status = 'rendering', last_error = NULL
                WHERE id = @id AND status IN ('pending', 'rendering')
                RETURNING id, tenant_id, source_key, source_type
                """, connection, tx);
            command.Parameters.AddWithValue("id", deckId);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            return await reader.ReadAsync(ct).ConfigureAwait(false)
                ? new DeckRecord(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3))
                : null;
        }, ct);

    public Task<int?> ReplaceSlidesAsync(Guid tenantId, Guid deckId, IReadOnlyList<NewSlide> slides, CancellationToken ct) =>
        TenantTransaction.RunAsync<int?>(dataSource, tenantId, async (connection, tx) =>
        {
            int previous;
            await using (var locked = new NpgsqlCommand("SELECT slide_count FROM knowledge.decks WHERE id = @id FOR UPDATE", connection, tx))
            {
                locked.Parameters.AddWithValue("id", deckId);
                if (await locked.ExecuteScalarAsync(ct).ConfigureAwait(false) is not int count)
                {
                    return null;
                }

                previous = count;
            }

            await using (var delete = new NpgsqlCommand("DELETE FROM knowledge.deck_slides WHERE deck_id = @id", connection, tx))
            {
                delete.Parameters.AddWithValue("id", deckId);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var batch = new NpgsqlBatch(connection, tx))
            {
                foreach (var slide in slides)
                {
                    var insert = new NpgsqlBatchCommand("""
                        INSERT INTO knowledge.deck_slides (tenant_id, deck_id, slide_index, image_key, title, text, notes)
                        VALUES (@tenant, @deck, @index, @key, @title, @text, @notes)
                        """);
                    insert.Parameters.AddWithValue("tenant", tenantId);
                    insert.Parameters.AddWithValue("deck", deckId);
                    insert.Parameters.AddWithValue("index", slide.SlideIndex);
                    insert.Parameters.AddWithValue("key", slide.ImageKey);
                    insert.Parameters.AddWithValue("title", (object?)slide.Text.Title ?? DBNull.Value);
                    insert.Parameters.AddWithValue("text", slide.Text.Text);
                    insert.Parameters.AddWithValue("notes", slide.Text.Notes);
                    batch.BatchCommands.Add(insert);
                }

                if (batch.BatchCommands.Count > 0)
                {
                    await batch.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            await using var update = new NpgsqlCommand("""
                UPDATE knowledge.decks SET status = 'ready', last_error = NULL, slide_count = @count, rendered_at = now()
                WHERE id = @id
                """, connection, tx);
            update.Parameters.AddWithValue("id", deckId);
            update.Parameters.AddWithValue("count", slides.Count);
            await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return previous;
        }, ct);

    public Task FailAsync(Guid tenantId, Guid deckId, string error, CancellationToken ct) =>
        TenantTransaction.RunAsync<object?>(dataSource, tenantId, async (connection, tx) =>
        {
            await using var command = new NpgsqlCommand(
                "UPDATE knowledge.decks SET status = 'error', last_error = @error WHERE id = @id", connection, tx);
            command.Parameters.AddWithValue("id", deckId);
            command.Parameters.AddWithValue("error", error.Length > MaxErrorLength ? error[..MaxErrorLength] : error);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return null;
        }, ct);
}
