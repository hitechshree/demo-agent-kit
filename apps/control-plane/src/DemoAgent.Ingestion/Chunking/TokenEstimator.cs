namespace DemoAgent.Ingestion.Chunking;

/// <summary>
/// Model-independent token estimate (ADR 0017): each whitespace-separated word counts one token per started 4
/// characters. Close to BPE counts for English prose (about 1.3 tokens per word); chunk sizes are targets, not limits.
/// </summary>
internal static class TokenEstimator
{
    public const int CharsPerToken = 4;

    public static int Word(string word) => Math.Max(1, (word.Length + CharsPerToken - 1) / CharsPerToken);

    public static int Count(string text) =>
        string.IsNullOrWhiteSpace(text) ? 0 : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Sum(Word);
}
