using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DemoAgent.Meetings.EntryPoints.Calendar;

/// <summary>Shared OAuth 2.0 token-endpoint and JSON GET calls of the calendar adapters (RFC 6749 section 5).</summary>
public static partial class OAuthHttp
{
    public static async Task<CalendarTokens> TokenAsync(HttpClient http, Uri tokenEndpoint,
        IReadOnlyDictionary<string, string> form, DateTimeOffset now, string? previousRefreshToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        using var content = new FormUrlEncodedContent(form);
        using var response = await http.PostAsync(tokenEndpoint, content, ct).ConfigureAwait(false);
        using var json = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // OAuth error codes are short ASCII identifiers; anything else is reduced to the status code.
            var error = json?.RootElement.TryGetProperty("error", out var e) == true && e.ValueKind == JsonValueKind.String
                        && SafeCode().IsMatch(e.GetString() ?? "")
                ? e.GetString()!
                : "http_" + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
            throw new CalendarProviderException(error, revoked: error == "invalid_grant");
        }

        var root = json?.RootElement ?? throw new CalendarProviderException("bad_token_response");
        var access = root.TryGetProperty("access_token", out var a) ? a.GetString() : null;
        if (string.IsNullOrEmpty(access))
        {
            throw new CalendarProviderException("bad_token_response");
        }

        var expiresIn = root.TryGetProperty("expires_in", out var x) && x.TryGetInt32(out var seconds) ? seconds : 3600;
        var refresh = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
        return new CalendarTokens(access, string.IsNullOrEmpty(refresh) ? previousRefreshToken : refresh,
            now + TimeSpan.FromSeconds(Math.Clamp(expiresIn, 60, 86_400)));
    }

    /// <summary>GET with a bearer token; 401/403 mean the grant no longer works.</summary>
    public static async Task<JsonDocument> GetJsonAsync(HttpClient http, Uri url, string accessToken,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new CalendarProviderException("http_" + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture),
                revoked: response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
        }

        return await ReadJsonAsync(response, ct).ConfigureAwait(false) ?? throw new CalendarProviderException("bad_response");
    }

    private static async Task<JsonDocument?> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            }
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [GeneratedRegex("^[a-z_]{1,40}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeCode();
}
