namespace DemoAgent.Ingestion.DocAi;

/// <summary>The Sarvam document service failed; the message is safe to store (no key, no document text).</summary>
public sealed class DocAiException : Exception
{
    public DocAiException()
    {
    }

    public DocAiException(string message)
        : base(message)
    {
    }

    public DocAiException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
