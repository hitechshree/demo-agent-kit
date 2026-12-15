namespace DemoAgent.PostProcessing.Llm;

/// <summary>
/// Where an OpenAI-compatible chat endpoint lives for a <c>provider/model-id</c> setting: <c>ollama/</c> uses the local
/// Ollama server's <c>/v1</c> API without a key, <c>openai/</c> the OpenAI API with OPENAI_API_KEY. Other providers
/// are not wired in PostProcessing yet (ADR 0019).
/// </summary>
public sealed record LlmEndpoint(string Provider, string ModelId, Uri BaseUrl, string? ApiKey)
{
    public string Model => $"{Provider}/{ModelId}";

    public static LlmEndpoint FromSettings(string model, string ollamaBaseUrl, string? openAiApiKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        var slash = model.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash == model.Length - 1)
        {
            throw new InvalidOperationException("LLM_STRONG_MODEL must look like provider/model-id.");
        }

        var provider = model[..slash].ToLowerInvariant();
        var id = model[(slash + 1)..];
        return provider switch
        {
            "ollama" => new LlmEndpoint(provider, id, new Uri(ollamaBaseUrl.TrimEnd('/') + "/v1/"), null),
            "openai" when !string.IsNullOrWhiteSpace(openAiApiKey) =>
                new LlmEndpoint(provider, id, new Uri("https://api.openai.com/v1/"), openAiApiKey),
            "openai" => throw new InvalidOperationException("LLM_STRONG_MODEL uses openai/ but OPENAI_API_KEY is empty."),
            _ => throw new InvalidOperationException(
                $"PostProcessing supports ollama/ and openai/ models; LLM_STRONG_MODEL uses '{provider}/'."),
        };
    }
}
