using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Assertions on HTTP responses and RFC 9457 problem bodies.</summary>
internal static class ApiAssert
{
    public static async Task<JsonElement> Ok(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}, got {(int)response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>Checks status, problem type and the trace id; returns the problem body.</summary>
    public static async Task<JsonElement> Problem(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"Expected {(int)status}, got {(int)response.StatusCode}: {text}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = JsonDocument.Parse(text).RootElement.Clone();
        Assert.Equal("https://errors.demoagent.dev/" + code, body.GetProperty("type").GetString());
        Assert.Equal((int)status, body.GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("trace_id").GetString()));
        Assert.True(body.TryGetProperty("errors", out _));
        return body;
    }

    /// <summary>A 400 whose <c>errors</c> names <paramref name="field"/>.</summary>
    public static async Task Invalid(HttpResponseMessage response, string field)
    {
        var body = await Problem(response, HttpStatusCode.BadRequest, "validation_failed");
        var errors = body.GetProperty("errors");
        Assert.True(errors.ValueKind == JsonValueKind.Object && errors.TryGetProperty(field, out _),
            $"errors has no '{field}': {errors}");
    }

    public static Task Forbidden(HttpResponseMessage response) =>
        Problem(response, HttpStatusCode.Forbidden, "forbidden");

    public static Task NotFound(HttpResponseMessage response) =>
        Problem(response, HttpStatusCode.NotFound, "not_found");

    public static Task<HttpResponseMessage> PutJson(this HttpClient client, string url, object body) =>
        client.PutAsJsonAsync(url, body, Snake);

    public static Task<HttpResponseMessage> PostJson(this HttpClient client, string url, object body) =>
        client.PostAsJsonAsync(url, body, Snake);

    public static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
}
