using System.Net.Http.Headers;
using System.Text;

namespace DemoAgent.Integrations.Webhooks;

/// <summary>
/// POSTs one signed delivery. The response body is never read or stored (it may echo data); errors are the status
/// code or the exception type only.
/// </summary>
public sealed class WebhookSender(HttpClient http, WebhookTargetGuard guard, TimeProvider clock)
{
    public const string UserAgent = "DemoAgent-Webhooks/1.0";

    public async Task<WebhookAttempt> SendAsync(string url, string body, string secret, string eventType, Guid deliveryId,
        CancellationToken ct)
    {
        if (guard.CheckUrl(url) is { } refused)
        {
            return new WebhookAttempt(false, null, "refused: " + refused);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("DemoAgent-Webhooks", "1.0"));
        request.Headers.Add(WebhookEvents.SignatureHeader, WebhookSigner.Sign(secret, clock.GetUtcNow().ToUnixTimeSeconds(), body));
        request.Headers.Add(WebhookEvents.EventHeader, eventType);
        request.Headers.Add(WebhookEvents.DeliveryHeader, deliveryId.ToString("D"));
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            return response.IsSuccessStatusCode
                ? new WebhookAttempt(true, status, null)
                : new WebhookAttempt(false, status, status is >= 300 and < 400 ? $"HTTP {status} (redirects are not followed)" : $"HTTP {status}");
        }
        catch (HttpRequestException ex)
        {
            return new WebhookAttempt(false, null, "connection failed: " + ex.HttpRequestError);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WebhookAttempt(false, null, "timeout");
        }
    }
}
