extern alias postprocessing;
using System.Net;
using System.Text.Json;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Sarvam;
using postprocessing::DemoAgent.PostProcessing;
using postprocessing::DemoAgent.PostProcessing.Llm;

namespace DemoAgent.UnitTests.Sarvam;

public sealed class SarvamLlmTests
{
    private const string Key = "test-sarvam-key";
    private static readonly string Answer =
        JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = "{\"summary\":\"सारांश\"}" } } } });

    private static OpenAiCompatibleLlmClient Client(ScriptedHandler handler, int retries = 2) => new(new HttpClient(handler),
        LlmEndpoint.FromSettings("sarvam/sarvam-105b", "http://ollama:11434", null, Key, null),
        TransientHttpRetry.Create(retries, TimeSpan.FromMilliseconds(1)));

    [Fact]
    public async Task Sarvam_brief_model_uses_v2_chat_with_reasoning_off()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.OK, Answer);
        var client = Client(handler);

        Assert.Equal("{\"summary\":\"सारांश\"}", await client.CompleteJsonAsync([new LlmMessage("user", "brief")], default));
        Assert.Equal("sarvam/sarvam-105b", client.Model);
        var seen = handler.Seen.Single();
        Assert.Equal("https://api.sarvam.ai/v2/chat/completions", seen.Uri.ToString());
        Assert.Equal("Bearer " + Key, seen.Headers["Authorization"]);
        using var body = JsonDocument.Parse(seen.Body);
        Assert.Equal("sarvam-105b", body.RootElement.GetProperty("model").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("reasoning_effort").ValueKind);
        Assert.Equal("json_object", body.RootElement.GetProperty("response_format").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Credits_exhausted_is_not_retried_and_says_so()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.PaymentRequired).Then(HttpStatusCode.OK, Answer);
        var error = await Assert.ThrowsAsync<LlmException>(() => Client(handler).CompleteJsonAsync([new LlmMessage("user", "x")], default));

        Assert.Single(handler.Seen);
        Assert.False(error.Retryable);
        Assert.Equal(402, error.StatusCode);
        Assert.Equal(SarvamApi.CreditsExhaustedMessage, error.Message);
        Assert.DoesNotContain(Key, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Other_providers_report_402_generically()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.PaymentRequired);
        var client = new OpenAiCompatibleLlmClient(new HttpClient(handler), LlmEndpoint.FromSettings("openai/gpt", "x", "sk-test"));
        var error = await Assert.ThrowsAsync<LlmException>(() => client.CompleteJsonAsync([new LlmMessage("user", "x")], default));
        Assert.Contains("402", error.Message, StringComparison.Ordinal);
        Assert.False(error.Retryable);
        Assert.False(LlmEndpoint.FromSettings("openai/gpt", "x", "sk-test").DisableReasoning);
    }

    [Fact]
    public async Task Transient_failures_are_retried_with_a_fresh_request()
    {
        var handler = new ScriptedHandler().Then(HttpStatusCode.ServiceUnavailable).ThenThrow(new HttpRequestException("reset"))
            .Then(HttpStatusCode.OK, Answer);
        Assert.NotEmpty(await Client(handler).CompleteJsonAsync([new LlmMessage("user", "x")], default));
        Assert.Equal(3, handler.Seen.Count);
        Assert.All(handler.Seen, s => Assert.Contains("sarvam-105b", s.Body, StringComparison.Ordinal));

        var down = new ScriptedHandler().Then(HttpStatusCode.ServiceUnavailable).Then(HttpStatusCode.ServiceUnavailable);
        var error = await Assert.ThrowsAsync<LlmException>(() => Client(down, retries: 1).CompleteJsonAsync([new LlmMessage("user", "x")], default));
        Assert.True(error.Retryable);
        Assert.Equal(503, error.StatusCode);
        Assert.Equal(2, down.Seen.Count);
    }

    [Fact]
    public void Sarvam_endpoint_needs_a_key_and_an_https_base_url()
    {
        var endpoint = LlmEndpoint.FromSettings("sarvam/sarvam-105b", "x", null, Key, "https://gateway.example/sarvam");
        Assert.Equal("https://gateway.example/sarvam/v2/", endpoint.BaseUrl.ToString());
        Assert.True(endpoint.DisableReasoning);
        Assert.DoesNotContain(Key, endpoint.ToString(), StringComparison.Ordinal);
        var missing = Assert.Throws<InvalidOperationException>(() => LlmEndpoint.FromSettings("sarvam/sarvam-105b", "x", null, " ", null));
        Assert.Contains("SARVAM_API_KEY", missing.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => LlmEndpoint.FromSettings("sarvam/sarvam-105b", "x", null, Key, "http://api.sarvam.ai"));
        Assert.True(new LlmException("x").Retryable);
    }

    [Fact]
    public void Brief_retry_setting_is_range_checked()
    {
        var options = new PostProcessingOptions { AppConnection = "Host=x", RabbitMqUrl = "amqp://x", LlmMaxRetries = 6 };
        Assert.Throws<InvalidOperationException>(() => PostProcessingSetup.RequireSettings(options, true));
        options.LlmMaxRetries = 0;
        PostProcessingSetup.RequireSettings(options, true);
    }
}
