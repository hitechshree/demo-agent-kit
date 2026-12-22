namespace DemoAgent.Shared.Embeddings;

/// <summary>The embedding service failed or answered something unusable. The message never holds keys or input text.</summary>
public sealed class EmbeddingException : Exception
{
    public EmbeddingException()
    {
    }

    public EmbeddingException(string message)
        : base(message)
    {
    }

    public EmbeddingException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
