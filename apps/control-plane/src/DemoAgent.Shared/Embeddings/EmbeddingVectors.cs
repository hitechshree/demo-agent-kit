namespace DemoAgent.Shared.Embeddings;

/// <summary>
/// The database stores <c>vector(1536)</c> (02-database.md). A model with fewer dimensions is stored zero-padded:
/// padding changes neither dot products nor norms, so cosine distances are exactly those of the native vectors
/// (ADR 0017). Longer vectors are refused.
/// </summary>
public static class EmbeddingVectors
{
    public const int StoredDimensions = 1536;

    public static float[] ToStored(float[] vector)
    {
        ArgumentNullException.ThrowIfNull(vector);
        if (vector.Length > StoredDimensions)
        {
            throw new ArgumentException($"Embeddings longer than {StoredDimensions} dimensions do not fit the database.", nameof(vector));
        }

        if (vector.Length == StoredDimensions)
        {
            return vector;
        }

        var stored = new float[StoredDimensions];
        vector.CopyTo(stored, 0);
        return stored;
    }
}
