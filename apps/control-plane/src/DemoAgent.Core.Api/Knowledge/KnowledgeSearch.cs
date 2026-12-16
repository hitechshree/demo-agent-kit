using DemoAgent.Core.Api.Data;
using DemoAgent.Shared.Embeddings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Pgvector;

namespace DemoAgent.Core.Api.Knowledge;

/// <summary>
/// Searches the current tenant's chunks (RLS through the scope's tenant) of the sources for one app plus the
/// tenant-wide sources (no app). Candidates: nearest neighbours by cosine distance (HNSW) united with trigram matches
/// (GIN), then ranked by <see cref="KnowledgeRanking"/>.
/// </summary>
internal sealed class KnowledgeSearch(DemoAgentDb db, IEmbeddingProvider embeddings)
{
    private const string Sql = """
        WITH vec AS (
          SELECT c.id FROM knowledge.chunks c
          WHERE c.source_id = ANY(@sources)
          ORDER BY c.embedding <=> @embedding
          LIMIT @pool
        ), trg AS (
          SELECT c.id FROM knowledge.chunks c
          WHERE c.source_id = ANY(@sources) AND @query <% c.text
          ORDER BY word_similarity(@query, c.text) DESC
          LIMIT @pool
        )
        SELECT c.id, c.source_id, c.doc_uri, c.doc_title, c.heading_path, c.text, c.language,
               (1 - (c.embedding <=> @embedding))::float8 AS vector_similarity,
               word_similarity(@query, c.text)::float8 AS term_similarity
        FROM knowledge.chunks c
        WHERE c.id IN (SELECT id FROM vec UNION SELECT id FROM trg)
        """;

    public async Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(string query, int topK, Guid? appId, CancellationToken ct)
    {
        var sources = await db.KnowledgeSources.AsNoTracking()
            .Where(s => appId == null || s.AppId == appId || s.AppId == null)
            .Select(s => s.Id).ToArrayAsync(ct).ConfigureAwait(false);
        if (sources.Length == 0)
        {
            return [];
        }

        var native = (await embeddings.EmbedAsync([query], EmbeddingPurpose.Query, ct).ConfigureAwait(false))[0];
        var embedding = new Vector(EmbeddingVectors.ToStored(native));
        var hits = new List<KnowledgeSearchHit>();
        var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (tx.ConfigureAwait(false))
        {
            var connection = (NpgsqlConnection)db.Database.GetDbConnection();
            var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
            // Wider HNSW search so the source filter still leaves enough neighbours; a looser trigram cut-off.
            await using (var settings = new NpgsqlCommand(
                "SELECT set_config('hnsw.ef_search', '200', true), set_config('pg_trgm.word_similarity_threshold', '0.5', true)",
                connection, transaction))
            {
                await settings.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var command = new NpgsqlCommand(Sql, connection, transaction);
            command.Parameters.AddWithValue("sources", sources);
            command.Parameters.AddWithValue("embedding", embedding);
            command.Parameters.AddWithValue("query", query);
            command.Parameters.AddWithValue("pool", KnowledgeRanking.PoolSize(topK));
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                hits.Add(new KnowledgeSearchHit(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? [] : reader.GetFieldValue<string[]>(4), reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    KnowledgeRanking.Score(reader.GetDouble(7), reader.GetDouble(8))));
            }
        }

        return [.. hits.OrderByDescending(h => h.Score).ThenBy(h => h.ChunkId).Take(topK)];
    }
}
