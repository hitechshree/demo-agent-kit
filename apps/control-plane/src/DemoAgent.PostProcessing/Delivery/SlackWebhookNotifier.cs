using System.Text;

namespace DemoAgent.PostProcessing.Delivery;

/// <summary>
/// <see cref="ISlackNotifier"/> for Slack incoming webhooks. The URL comes from the tenant's secret store entry, so it
/// is checked before use (SSRF guard): https, default port, no user info, host in SLACK_WEBHOOK_HOSTS. The HttpClient
/// does not follow redirects. The URL is a credential and is never logged.
/// </summary>
public sealed class SlackWebhookNotifier(HttpClient http, IReadOnlyList<string> allowedHosts) : ISlackNotifier
{
    public async Task PostAsync(string webhookUrl, string payloadJson, CancellationToken ct)
    {
        var uri = Validate(webhookUrl, allowedHosts);
        using var content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(uri, content, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Slack webhook answered HTTP {(int)response.StatusCode}.");
        }
    }

    public static Uri Validate(string webhookUrl, IReadOnlyList<string> allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        if (!Uri.TryCreate(webhookUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || uri.UserInfo.Length > 0 || !allowedHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The Slack webhook URL is not an allowed https webhook.", nameof(webhookUrl));
        }

        return uri;
    }
}
