using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace DemoAgent.Core.Api.Decks;

/// <summary>
/// Signed, expiring slide image URLs (ADR 0032). The stage page loads slides with a plain <c>&lt;img&gt;</c> (no
/// Authorization header), so the URL itself carries the grant: <c>/v1/slides/{tenant}.{deck}.{index}.{expires}.{sig}</c>
/// with an HMAC-SHA256 over the first four parts. The tenant in it comes from the validated JWT of whoever got the URL
/// (worker or admin) and cannot be altered without the key, so it is a server-issued claim, never client input (hard
/// rule 7). The key is <c>SLIDE_URL_SIGNING_KEY</c> (at least 32 bytes); in local/dev/test a random per-process key is
/// used when it is unset.
/// </summary>
public sealed class SlideUrlSigner
{
    public const string PathPrefix = "/v1/slides/";
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(3);
    public const int MinKeyBytes = 32;

    private readonly byte[] _key;
    private readonly TimeProvider _clock;

    public SlideUrlSigner(byte[] key, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < MinKeyBytes)
        {
            throw new ArgumentException($"The slide URL signing key needs at least {MinKeyBytes} bytes.", nameof(key));
        }

        _key = key.ToArray();
        _clock = clock;
    }

    public static SlideUrlSigner Create(string? configuredKey, bool developmentLike, TimeProvider clock)
    {
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            return new SlideUrlSigner(Encoding.UTF8.GetBytes(configuredKey), clock);
        }

        return developmentLike
            ? new SlideUrlSigner(RandomNumberGenerator.GetBytes(MinKeyBytes), clock)
            : throw new InvalidOperationException("SLIDE_URL_SIGNING_KEY is required outside local, dev and test.");
    }

    /// <summary>Relative URL (same origin as the stage page behind the Gateway) of one slide image.</summary>
    public string Url(Guid tenantId, Guid deckId, int slideIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slideIndex);
        var expires = _clock.GetUtcNow().Add(Lifetime).ToUnixTimeSeconds();
        var body = string.Create(CultureInfo.InvariantCulture, $"{tenantId:N}.{deckId:N}.{slideIndex}.{expires}");
        return PathPrefix + body + "." + Sign(body);
    }

    /// <summary>The slide a token grants, or null when it is malformed, tampered with or expired.</summary>
    public SlideGrant? Verify(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200)
        {
            return null;
        }

        var parts = token.Split('.');
        if (parts.Length != 5
            || !Guid.TryParseExact(parts[0], "N", out var tenant)
            || !Guid.TryParseExact(parts[1], "N", out var deck)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var expires))
        {
            return null;
        }

        var body = string.Join('.', parts[..4]);
        byte[] given;
        try
        {
            given = WebEncoders.Base64UrlDecode(parts[4]);
        }
        catch (FormatException)
        {
            return null;
        }

        if (!CryptographicOperations.FixedTimeEquals(given, Hmac(body)))
        {
            return null;
        }

        return _clock.GetUtcNow().ToUnixTimeSeconds() < expires ? new SlideGrant(tenant, deck, index) : null;
    }

    private string Sign(string body) => WebEncoders.Base64UrlEncode(Hmac(body));

    private byte[] Hmac(string body) => HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(body));
}
