namespace DemoAgent.Ingestion;

/// <summary>An expected ingestion failure; its message is safe to store as the source's <c>last_error</c>.</summary>
public sealed class IngestionException : Exception
{
    public IngestionException()
    {
    }

    public IngestionException(string message)
        : base(message)
    {
    }

    public IngestionException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
