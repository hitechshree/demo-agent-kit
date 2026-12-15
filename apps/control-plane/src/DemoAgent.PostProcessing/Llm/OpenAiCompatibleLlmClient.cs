using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DemoAgent.PostProcessing.Llm;

/// <summary>
/// <see cref="ILlmClient"/> over the OpenAI chat-completions API (<c>POST {base}/chat/completions</c>), which Ollama also
/// serves under <c>/v1</c>. JSON mode, low temperature; a reasoning model's <c>&lt;think&gt;</c> block is dropped. The
/// HttpClient's timeout bounds each call.
/// </summary>
public sealed class OpenAiCompatibleLlmClient(HttpClient http, LlmEndpoint endpoint) : ILlmClient
{
    public const int MaxOutputTokens = 2000;

    public string Model => endpoint.Model;

    public async Task<string> CompleteJsonAsync(IReadOnlyList<LlmMessage> messages, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var body = new JsonObject
        {
            ["model"] = endpoint.ModelId,
            ["messages"] = new JsonArray([.. messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content })]),
            ["temperature"] = 0.2,
            ["max_tokens"] = MaxOutputTokens,
            ["response_format"] = new JsonObject { ["type"] = "json_object" },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint.BaseUrl, "chat/completions"))
        {
            Content = JsonContent.Create(body),
        };
        if (endpoint.ApiKey is { Length: > 0 } key)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new LlmException($"Model call failed ({ex.GetType().Name}).", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new LlmException($"Model call failed with HTTP {(int)response.StatusCode}.");
            }

            var content = await ContentAsync(response, ct).ConfigureAwait(false);
            return StripReasoning(content);
        }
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
