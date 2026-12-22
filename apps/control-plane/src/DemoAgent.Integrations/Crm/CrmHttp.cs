using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DemoAgent.Integrations.Crm;

/// <summary>
/// Shared HTTP plumbing of the CRM adapters: JSON requests with a bearer-style header, status -> <see cref="CrmFailure"/>
/// (401 auth; 408, 429, 5xx and network errors transient; other 4xx permanent), and errors that never include bodies.
/// </summary>
internal static class CrmHttp
{
    public static HttpRequestMessage Json(HttpMethod method, Uri uri, string authScheme, string token, JsonNode? body)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue(authScheme, token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        return request;
    }

    /// <summary>Sends and returns the parsed JSON body (null when empty). Throws <see cref="CrmException"/> on failure.</summary>
    public static async Task<JsonNode?> SendAsync(HttpClient http, HttpRequestMessage request, string vendor, string operation,
        CancellationToken ct, params HttpStatusCode[] alsoOk)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(request);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new CrmException(CrmFailure.Transient, $"{vendor} {operation}: network error", null, ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new CrmException(CrmFailure.Transient, $"{vendor} {operation}: timeout", null, ex);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode && !alsoOk.Contains(response.StatusCode))
            {
                throw new CrmException(Classify(response.StatusCode), $"{vendor} {operation}: HTTP {status}", status);
            }

            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new CrmException(CrmFailure.Permanent, $"{vendor} {operation}: response is not JSON", status, ex);
            }
        }
    }

    public static CrmFailure Classify(HttpStatusCode status) => (int)status switch
    {
        401 => CrmFailure.Auth,
        408 or 429 => CrmFailure.Transient,
        >= 500 => CrmFailure.Transient,
        _ => CrmFailure.Permanent,
    };

    /// <summary>A string member, or throws a permanent failure naming the missing member (not the body).</summary>
    public static string RequireString(JsonNode? node, string vendor, string operation, params string[] path)
    {
        var current = node;
        foreach (var segment in path)
        {
            current = int.TryParse(segment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
                ? (current as JsonArray) is { } array && index < array.Count ? array[index] : null
                : (current as JsonObject)?[segment];
        }

        return current switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) && s.Length > 0 => s,
            JsonValue v when v.TryGetValue<long>(out var n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => throw new CrmException(CrmFailure.Permanent, $"{vendor} {operation}: response has no {string.Join('.', path)}"),
        };
    }
}
