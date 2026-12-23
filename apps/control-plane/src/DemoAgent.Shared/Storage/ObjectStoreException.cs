namespace DemoAgent.Shared.Storage;

/// <summary>An object store call failed. The message holds the operation and status only, never keys or credentials.</summary>
public sealed class ObjectStoreException : IOException
{
    public ObjectStoreException()
    {
    }

    public ObjectStoreException(string message)
        : base(message)
    {
    }

    public ObjectStoreException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
