using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Sarvam;
using Polly;

namespace DemoAgent.PostProcessing.Llm;

/// <summary>
/// <see cref="ILlmClient"/> over the OpenAI chat-completions API (<c>POST {base}/chat/completions</c>), which Ollama
/// serves under <c>/v1</c> and Sarvam under <c>/v2</c> (ADR 0037). JSON mode, low temperature; a reasoning model's
/// <c>&lt;think&gt;</c> block is dropped. The HttpClient's timeout bounds each attempt; transient failures (connection,
/// timeout, 408/429/5xx) are retried by the Polly pipeline, while 402 (no credits) and other 4xx fail at once as
/// non-retryable <see cref="LlmException"/>s.
/// </summary>
public sealed class OpenAiCompatibleLlmClient(HttpClient http, LlmEndpoint endpoint, ResiliencePipeline<HttpResponseMessage> retry)
    : ILlmClient
{
    public const int MaxOutputTokens = 2000;

    public OpenAiCompatibleLlmClient(HttpClient http, LlmEndpoint endpoint)
        : this(http, endpoint, ResiliencePipeline<HttpResponseMessage>.Empty)
    {
    }

    public string Model => endpoint.Model;

    public async Task<string> CompleteJsonAsync(IReadOnlyList<LlmMessage> messages, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var body = Body(messages);
        HttpResponseMessage response;
        try
        {
            response = await retry.ExecuteAsync(async token =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint.BaseUrl, "chat/completions"))
                {
                    Content = JsonContent.Create(body),
                };
                if (endpoint.ApiKey is { Length: > 0 } key)
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                }

                return await http.SendAsync(request, token).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new LlmException($"Model call failed ({ex.GetType().Name}).", ex);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.PaymentRequired)
            {
                throw new LlmException(endpoint.Provider == "sarvam" ? SarvamApi.CreditsExhaustedMessage
                    : "Model call failed with HTTP 402 (no credits left; not retried).", 402, retryable: false);
            }

            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                throw new LlmException($"Model call failed with HTTP {status}.", status,
                    TransientHttpRetry.IsTransient(response.StatusCode));
            }

            var content = await ContentAsync(response, ct).ConfigureAwait(false);
            return StripReasoning(content);
        }
    }

    internal JsonObject Body(IReadOnlyList<LlmMessage> messages)
    {
        var body = new JsonObject
        {
            ["model"] = endpoint.ModelId,
            ["messages"] = new JsonArray([.. messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content })]),
            ["temperature"] = 0.2,
            ["max_tokens"] = MaxOutputTokens,
            ["response_format"] = new JsonObject { ["type"] = "json_object" },
        };
        if (endpoint.DisableReasoning)
        {
            body["reasoning_effort"] = null;
        }

        return body;
    }

    /// <summary>Removes a leading <c>&lt;think&gt;...&lt;/think&gt;</c> block that some local reasoning models emit.</summary>
    public static string StripReasoning(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var end = content.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        return (end >= 0 ? content[(end + "</think>".Length)..] : content).Trim();
    }

    private static async Task<string> ContentAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false),
                cancellationToken: ct).ConfigureAwait(false);
            var message = doc.RootElement.GetProperty("choices")[0].GetProperty("message");
            var content = message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            return string.IsNullOrWhiteSpace(content) ? throw new LlmException("Model returned an empty answer.") : content;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IndexOutOfRangeException or InvalidOperationException)
        {
            throw new LlmException("Model returned an unexpected response.", ex);
        }
    }
}
