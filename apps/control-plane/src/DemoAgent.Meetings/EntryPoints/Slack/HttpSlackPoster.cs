using System.Net.Http.Json;

namespace DemoAgent.Meetings.EntryPoints.Slack;

/// <summary>
/// Slack <c>response_url</c> follow-ups (ephemeral, https only, host in SLACK_WEBHOOK_HOSTS so a forged URL cannot
/// make the service call anywhere else). Errors surface as <see cref="HttpRequestException"/> with the status only.
/// </summary>
public sealed class HttpSlackPoster(HttpClient http, SlackHosts hosts) : ISlackPoster
{
    public async Task PostAsync(Uri responseUrl, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(responseUrl);
        if (!hosts.Allows(responseUrl))
        {
            throw new HttpRequestException("Slack response URL host not allowed.");
        }

        using var response = await http.PostAsJsonAsync(responseUrl,
            new { response_type = "ephemeral", replace_original = false, text }, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Slack answered {(int)response.StatusCode}.", null, response.StatusCode);
        }
    }
}
