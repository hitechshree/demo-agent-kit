using System.Net;
using Polly;
using Polly.Retry;

namespace DemoAgent.Shared.Http;

/// <summary>
/// Polly retry for calls to external model providers (ADR 0037): connection failures, per-try timeouts and HTTP 408,
/// 429, 500, 502, 503 and 504 are retried with exponential backoff and jitter; a <c>Retry-After</c> of at most
/// <see cref="MaxRetryAfter"/> is honoured. Everything else, notably 402 (credits exhausted), 401/403 and 400, is
/// returned at once. The caller builds a fresh request per attempt (a sent request cannot be sent again).
/// </summary>
public static class TransientHttpRetry
{
    public const int DefaultMaxRetries = 3;
    public static readonly TimeSpan DefaultBaseDelay = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);

    /// <summary>A pipeline with up to <paramref name="maxRetries"/> retries; 0 means no retries.</summary>
    public static ResiliencePipeline<HttpResponseMessage> Create(int maxRetries = DefaultMaxRetries, TimeSpan? baseDelay = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        if (maxRetries == 0)
        {
            return ResiliencePipeline<HttpResponseMessage>.Empty;
        }

        return new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddRetry(new RetryStrategyOptions<HttpResponseMessage>
            {
                MaxRetryAttempts = maxRetries,
                Delay = baseDelay ?? DefaultBaseDelay,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldHandle = args => ValueTask.FromResult(ShouldRetry(args.Outcome, args.Context.CancellationToken)),
                DelayGenerator = args => ValueTask.FromResult(RetryAfter(args.Outcome.Result)),
            })
            .Build();
    }

    /// <summary>True for statuses worth another attempt. 402 is never one: more attempts cannot add credits.</summary>
    public static bool IsTransient(HttpStatusCode status) => status is HttpStatusCode.RequestTimeout
        or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
        or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    internal static bool ShouldRetry(Outcome<HttpResponseMessage> outcome, CancellationToken ct) => outcome.Exception switch
    {
        HttpRequestException => true,
        // HttpClient's own timeout surfaces as a TaskCanceledException while the caller's token is still live.
        TaskCanceledException or TimeoutException => !ct.IsCancellationRequested,
        null => outcome.Result is { } response && IsTransient(response.StatusCode),
        _ => false,
    };

    /// <summary>The server's Retry-After when it is short enough, else null (Polly's backoff applies).</summary>
    internal static TimeSpan? RetryAfter(HttpResponseMessage? response)
    {
        var header = response?.Headers.RetryAfter;
        var delay = header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        return delay is { } d && d > TimeSpan.Zero && d <= MaxRetryAfter ? d : null;
    }
}
