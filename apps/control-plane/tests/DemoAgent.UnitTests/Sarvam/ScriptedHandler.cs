using System.Net;
using System.Text;

namespace DemoAgent.UnitTests.Sarvam;

/// <summary>One request as the fake server saw it (content read before the client disposed it).</summary>
internal sealed record SeenRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string Body);

/// <summary>
/// Fake HTTP server for provider adapters (hard rule 11): answers each request with the next scripted response, or with
/// <see cref="Fallback"/> when the script is used up, and records what was sent.
/// </summary>
internal sealed class ScriptedHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpResponseMessage>> _script = new();

    public List<SeenRequest> Seen { get; } = [];

    public Func<SeenRequest, HttpResponseMessage>? Fallback { get; set; }

    public ScriptedHandler Then(HttpStatusCode status, string body = "{}", TimeSpan? retryAfter = null)
    {
        _script.Enqueue(() =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (retryAfter is { } delay)
            {
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(delay);
            }

            return response;
        });
        return this;
    }

    public ScriptedHandler ThenThrow(Exception error)
    {
        _script.Enqueue(() => throw error);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var seen = new SeenRequest(request.Method, request.RequestUri!, headers, body);
        Seen.Add(seen);
        if (_script.Count > 0)
        {
            return _script.Dequeue()();
        }

        return Fallback?.Invoke(seen) ?? throw new InvalidOperationException("No scripted response left.");
    }
}
