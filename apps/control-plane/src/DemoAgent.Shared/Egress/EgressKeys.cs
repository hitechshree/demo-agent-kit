using System.Security.Cryptography;
using System.Text;

namespace DemoAgent.Shared.Egress;

/// <summary>
/// Redis layout read by the egress proxy helper (<c>infra/egress-proxy/egress_allowlist.py</c>, ADR 0044). Only the
/// Orchestrator and Core.Api write under <c>egress:</c>; the worker's Redis user has no access to it.
/// </summary>
public static class EgressKeys
{
    public const string SessionPrefix = "egress:session:";
    public const string AppPrefix = "egress:app:";
    public const string TokenSha256Field = "token_sha256";
    public const string AppIdField = "app_id";
    public const string UrlAllowlistField = "url_allowlist";

    /// <summary>A session grant outlives the session's own limit by this much (then Redis drops it).</summary>
    public static readonly TimeSpan SessionMargin = TimeSpan.FromMinutes(10);

    /// <summary>An app's current allowlist is refreshed on every create/update; sessions fall back to their snapshot.</summary>
    public static readonly TimeSpan AppTtl = TimeSpan.FromHours(24);

    private const int TokenBytes = 32;

    public static string SessionKey(Guid sessionId) => SessionPrefix + sessionId.ToString("D");

    public static string AppKey(Guid appId) => AppPrefix + appId.ToString("D");

    public static TimeSpan SessionTtl(int maxMinutes) => TimeSpan.FromMinutes(Math.Max(1, maxMinutes)) + SessionMargin;

    /// <summary>A fresh proxy password: 32 random bytes, base64url (43 characters, matches the contract pattern).</summary>
    public static string NewProxyToken() => Base64Url(RandomNumberGenerator.GetBytes(TokenBytes));

    /// <summary>Lower-case hex SHA-256 of the token: the only form of it stored in Redis.</summary>
    public static string TokenSha256(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
