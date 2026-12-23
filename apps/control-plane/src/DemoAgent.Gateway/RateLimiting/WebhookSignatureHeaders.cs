using System.Text.RegularExpressions;

namespace DemoAgent.Gateway.RateLimiting;

/// <summary>
/// Cheap presence and format check of a provider's webhook signature headers (ADR 0046). It does not verify the
/// signature (the Gateway holds no provider secrets; Meetings and Integrations verify): it only decides whether a
/// request may be charged to the provider's shared bucket, so unsigned floods cannot use up the real provider's budget.
/// </summary>
public static partial class WebhookSignatureHeaders
{
    /// <summary>What the request carries for its provider.</summary>
    public enum Kind
    {
        /// <summary>The provider has no header signature scheme known here (shared bucket charged as before).</summary>
        NoScheme,

        /// <summary>The provider's signature headers are present and well-formed.</summary>
        WithSignature,

        /// <summary>The provider signs with headers, but they are missing or malformed.</summary>
        WithoutSignature,
    }

    public static Kind Classify(string provider, IHeaderDictionary headers)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(headers);
        bool? signed = provider switch
        {
            // Standard Webhooks / Svix (Recall): id, unix timestamp, space-separated "v1,<base64>" (ADR 0024).
            "meeting-provider" => StandardWebhooks(headers, "webhook-") || StandardWebhooks(headers, "svix-"),
            // HubSpot v3: base64 HMAC plus a millisecond timestamp; v1/v2: hex SHA-256.
            "hubspot" => (Matches(headers, "X-HubSpot-Signature-v3", Base64()) && Matches(headers, "X-HubSpot-Request-Timestamp", Digits()))
                || Matches(headers, "X-HubSpot-Signature", Hex64()),
            // Slack: "v0=<hex sha256>" plus a unix timestamp.
            "slack" => Matches(headers, "X-Slack-Signature", SlackSignature()) && Matches(headers, "X-Slack-Request-Timestamp", Digits()),
            // Google push notifications: channel id and the channel token we set when subscribing.
            "google" => Matches(headers, "X-Goog-Channel-ID", Token()) && Matches(headers, "X-Goog-Channel-Token", Token()),
            // Microsoft Graph (clientState in the body) and Salesforce outbound messages sign in the body: no header check.
            _ => null,
        };
        return signed switch
        {
            null => Kind.NoScheme,
            true => Kind.WithSignature,
            false => Kind.WithoutSignature,
        };
    }

    private static bool StandardWebhooks(IHeaderDictionary headers, string prefix) =>
        Matches(headers, prefix + "id", Token()) && Matches(headers, prefix + "timestamp", Digits())
        && Matches(headers, prefix + "signature", StandardSignature());

    private static bool Matches(IHeaderDictionary headers, string name, Regex pattern) =>
        headers.TryGetValue(name, out var values) && values.Count == 1 && values[0] is { Length: > 0 and <= 1024 } value
        && pattern.IsMatch(value);

    [GeneratedRegex(@"^[0-9]{1,16}$", RegexOptions.CultureInvariant)]
    private static partial Regex Digits();

    [GeneratedRegex(@"^[A-Za-z0-9._:-]{1,256}$", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    [GeneratedRegex(@"^[A-Za-z0-9+/]{16,}={0,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex Base64();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Hex64();

    [GeneratedRegex(@"^v0=[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlackSignature();

    [GeneratedRegex(@"^v1,[A-Za-z0-9+/]{16,}={0,2}( v1,[A-Za-z0-9+/]{16,}={0,2})*$", RegexOptions.CultureInvariant)]
    private static partial Regex StandardSignature();
}
