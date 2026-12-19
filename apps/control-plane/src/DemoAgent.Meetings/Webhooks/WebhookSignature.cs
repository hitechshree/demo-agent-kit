using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DemoAgent.Meetings.Webhooks;

/// <summary>
/// Verifies provider webhooks the way Recall.ai signs them (Standard Webhooks; ADR 0024): headers <c>webhook-id</c>,
/// <c>webhook-timestamp</c> (unix seconds) and <c>webhook-signature</c> (space-separated <c>v1,&lt;base64&gt;</c>), HMAC-SHA256
/// over <c>{id}.{timestamp}.{raw body}</c> with the <c>whsec_</c> secret (base64 after the prefix). Legacy <c>svix-*</c>
/// headers are accepted too. Timestamps more than 5 minutes from now are rejected (03-api.md section 1).
/// </summary>
public sealed class WebhookSignature
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);
    private const string SecretPrefix = "whsec_";
    private readonly byte[] _key;

    public WebhookSignature(string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        _key = secret.StartsWith(SecretPrefix, StringComparison.Ordinal)
            ? Convert.FromBase64String(secret[SecretPrefix.Length..])
            : Encoding.UTF8.GetBytes(secret);
    }

    /// <summary>The signature value for these inputs (also used by tests and the fake provider).</summary>
    public string Sign(string id, long timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{id}.{timestamp}."));
        var content = new byte[prefix.Length + body.Length];
        prefix.CopyTo(content, 0);
        body.CopyTo(content.AsSpan(prefix.Length));
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(_key, content));
    }

    public WebhookCheck Verify(string? id, string? timestamp, string? signatures, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 200 || string.IsNullOrWhiteSpace(signatures)
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return WebhookCheck.Malformed;
        }

        var sent = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(seconds, 0, 253_402_300_799));
        if ((now - sent).Duration() > Tolerance)
        {
            return WebhookCheck.Stale;
        }

        var expected = Encoding.ASCII.GetBytes(Sign(id, seconds, body));
        foreach (var candidate in signatures.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (candidate.StartsWith("v1,", StringComparison.Ordinal)
                && CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(candidate)))
            {
                return WebhookCheck.Valid;
            }
        }

        return WebhookCheck.BadSignature;
    }
}

public enum WebhookCheck
{
    Valid,
    Malformed,
    Stale,
    BadSignature,
}
