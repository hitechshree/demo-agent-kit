namespace DemoAgent.PostProcessing.Llm;

/// <summary>
/// The strong model, for JSON answers (hard rule 11: OpenAI-compatible HTTP adapter in production, a fake in tests).
/// Throws <see cref="LlmException"/> when no answer could be obtained.
/// </summary>
public interface ILlmClient
{
    /// <summary>The model id recorded with each brief (<c>provider/model-id</c>).</summary>
    string Model { get; }

    /// <summary>Sends the conversation and returns the assistant's text, asking for a JSON object.</summary>
    Task<string> CompleteJsonAsync(IReadOnlyList<LlmMessage> messages, CancellationToken ct);
}
