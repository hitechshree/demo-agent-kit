namespace DemoAgent.PostProcessing.Llm;

/// <summary>The model call failed (transport, status, timeout or empty answer). The message never contains keys.</summary>
public sealed class LlmException : Exception
{
    public LlmException()
    {
    }

    public LlmException(string message)
        : base(message)
    {
    }

    public LlmException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
