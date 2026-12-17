using System.Net.Http.Headers;

namespace DemoAgent.Shared.Sarvam;

/// <summary>
/// Facts shared by the Sarvam AI adapters (ADR 0037, docs.sarvam.ai read 2026-12-16): one key for every API, sent in
/// the <c>api-subscription-key</c> header; HTTP 402 means the account has no credits left.
/// </summary>
public static class SarvamApi
{
    public const string DefaultBaseUrl = "https://api.sarvam.ai";
    public const string KeyHeader = "api-subscription-key";
    public const string CreditsExhaustedMessage = "Sarvam AI answered 402: the account has no credits left (top up; not retried).";

    /// <summary>The base URL with a trailing slash; https only, except a loopback host (tests, local mocks).</summary>
    public static Uri BaseUri(string? baseUrl)
    {
        var value = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim();
        if (!Uri.TryCreate(value.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidOperationException("SARVAM_BASE_URL must be an https URL.");
        }

        return uri;
    }

    /// <summary>The key, or a startup error naming what needs it. The key itself is never part of a message.</summary>
    public static string RequireKey(string? apiKey, string usedBy) =>
        string.IsNullOrWhiteSpace(apiKey)
            ? throw new InvalidOperationException($"SARVAM_API_KEY is required for {usedBy}.")
            : apiKey.Trim();

    public static void AddKey(HttpRequestHeaders headers, string apiKey)
    {
        ArgumentNullException.ThrowIfNull(headers);
        headers.TryAddWithoutValidation(KeyHeader, apiKey);
    }
}
