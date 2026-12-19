using DemoAgent.Ingestion.Chunking;

namespace DemoAgent.Ingestion.Data;

/// <summary>A chunk to insert, with its stored (zero-padded, ADR 0017) embedding.</summary>
internal sealed record NewChunk(ChunkText Chunk, float[] Embedding);
