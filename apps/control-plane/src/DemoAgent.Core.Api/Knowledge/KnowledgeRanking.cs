namespace DemoAgent.Core.Api.Knowledge;

/// <summary>
/// Hybrid ranking of search candidates (ADR 0017): cosine similarity from the HNSW index, re-ranked with pg_trgm word
/// similarity so exact terms (product names, "SAML", "SOC 2") lift the chunks that contain them.
/// </summary>
internal static class KnowledgeRanking
{
    public const double VectorWeight = 0.7;
    public const double TermWeight = 0.3;

    public static double Score(double vectorSimilarity, double termSimilarity) =>
        Math.Round((VectorWeight * Math.Clamp(vectorSimilarity, -1, 1)) + (TermWeight * Math.Clamp(termSimilarity, 0, 1)), 6);

    /// <summary>Candidates to fetch from each index for <paramref name="topK"/> results.</summary>
    public static int PoolSize(int topK) => Math.Max(topK * 4, 20);
}
