using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DemoAgent.Meetings.EntryPoints.Slack;

/// <summary>
/// Slack request signing (v0): <c>X-Slack-Signature = "v0=" + hex(HMAC-SHA256(signing secret, "v0:" + timestamp + ":" +
/// raw body))</c>, <c>X-Slack-Request-Timestamp</c> in unix seconds, rejected when more than 5 minutes from now;
/// constant-time comparison (ADR 0034).
/// </summary>
public sealed class SlackSignature
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);
    private readonly byte[] _key;

    public SlackSignature(string signingSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(signingSecret);
        _key = Encoding.UTF8.GetBytes(signingSecret);
    }

    public string Sign(long timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"v0:{timestamp}:"));
        var content = new byte[prefix.Length + body.Length];
        prefix.CopyTo(content, 0);
        body.CopyTo(content.AsSpan(prefix.Length));
        return "v0=" + Convert.ToHexStringLower(HMACSHA256.HashData(_key, content));
    }

    public SlackCheck Verify(string? timestamp, string? signature, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(signature) || signature.Length > 100
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return SlackCheck.Malformed;
        }

        var sent = DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(seconds, 0, 253_402_300_799));
        if ((now - sent).Duration() > Tolerance)
        {
            return SlackCheck.Stale;
        }

        var expected = Encoding.ASCII.GetBytes(Sign(seconds, body));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(signature))
            ? SlackCheck.Valid
            : SlackCheck.BadSignature;
    }
}
