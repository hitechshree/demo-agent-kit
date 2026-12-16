using DemoAgent.Shared.Sarvam;

namespace DemoAgent.PostProcessing.Llm;

/// <summary>
/// Where an OpenAI-compatible chat endpoint lives for a <c>provider/model-id</c> setting: <c>ollama/</c> uses the local
/// Ollama server's <c>/v1</c> API without a key, <c>openai/</c> the OpenAI API with OPENAI_API_KEY, <c>sarvam/</c>
/// Sarvam AI's V2 chat (<c>SARVAM_BASE_URL/v2/chat/completions</c>, e.g. <c>sarvam/sarvam-105b</c>) with SARVAM_API_KEY
/// (ADR 0037). Other providers are not wired in PostProcessing yet (ADR 0019).
/// </summary>
public sealed record LlmEndpoint(string Provider, string ModelId, Uri BaseUrl, string? ApiKey)
{
    public string Model => $"{Provider}/{ModelId}";

    /// <summary>
    /// Sarvam-105B thinks by default and bills the reasoning as output; the brief needs none, so it is switched off
    /// (<c>reasoning_effort: null</c>) and the whole token budget goes to the JSON answer.
    /// </summary>
    public bool DisableReasoning => Provider == "sarvam";

    /// <summary>The key is never part of the record's text (logs, exceptions).</summary>
    public override string ToString() => $"LlmEndpoint {{ Model = {Model}, BaseUrl = {BaseUrl} }}";

    public static LlmEndpoint FromSettings(string model, string ollamaBaseUrl, string? openAiApiKey) =>
        FromSettings(model, ollamaBaseUrl, openAiApiKey, sarvamApiKey: null, sarvamBaseUrl: null);

    public static LlmEndpoint FromSettings(string model, string ollamaBaseUrl, string? openAiApiKey, string? sarvamApiKey,
        string? sarvamBaseUrl)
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
            "sarvam" => new LlmEndpoint(provider, id, new Uri(SarvamApi.BaseUri(sarvamBaseUrl), "v2/"),
                SarvamApi.RequireKey(sarvamApiKey, "LLM_STRONG_MODEL=sarvam/...")),
            _ => throw new InvalidOperationException(
                $"PostProcessing supports ollama/, openai/ and sarvam/ models; LLM_STRONG_MODEL uses '{provider}/'."),
        };
    }
}
