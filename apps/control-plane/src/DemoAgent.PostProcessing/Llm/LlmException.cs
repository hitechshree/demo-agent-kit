namespace DemoAgent.PostProcessing.Llm;

/// <summary>
/// The model call failed (transport, status, timeout or empty answer). The message never contains keys.
/// <see cref="Retryable"/> is false when another attempt cannot help (402 credits exhausted, 401/403, 400).
/// </summary>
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

    public LlmException(string message, int? statusCode, bool retryable)
        : base(message)
    {
        StatusCode = statusCode;
        Retryable = retryable;
    }

    /// <summary>HTTP status of the failed call, when there was one.</summary>
    public int? StatusCode { get; }

    public bool Retryable { get; } = true;
}
