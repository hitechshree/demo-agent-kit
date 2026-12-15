using System.Text.RegularExpressions;

namespace DemoAgent.Shared.Embeddings;

/// <summary>
/// Deterministic, offline embeddings for tests and keyless dev (hard rule 11): hashed bag of lower-cased words, L2
/// normalised, so texts that share words are close. Not semantic; never used when a real model is configured.
/// </summary>
public sealed partial class FakeEmbeddingProvider(int dimensions) : IEmbeddingProvider
{
    public string Model => "fake/hash";

    public int Dimensions { get; } = dimensions > 0 ? dimensions : throw new ArgumentOutOfRangeException(nameof(dimensions));

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(texts);
        IReadOnlyList<float[]> vectors = [.. texts.Select(Embed)];
        return Task.FromResult(vectors);
    }

    public float[] Embed(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var vector = new float[Dimensions];
        foreach (Match word in Words().Matches(text.ToLowerInvariant()))
        {
            var hash = Fnv1a(word.Value);
            vector[(int)(hash % (uint)Dimensions)] += (hash & 0x8000_0000) == 0 ? 1f : -1f;
        }

        var norm = MathF.Sqrt(vector.Sum(v => v * v));
        if (norm == 0)
        {
            // A zero vector has no cosine distance; empty text gets a fixed unit vector instead.
            vector[0] = 1f;
            return vector;
        }

        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] /= norm;
        }

        return vector;
    }

    private static uint Fnv1a(string value)
    {
        var hash = 2166136261u;
        foreach (var c in value)
        {
            hash = (hash ^ c) * 16777619u;
        }

        return hash;
    }

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();
}
