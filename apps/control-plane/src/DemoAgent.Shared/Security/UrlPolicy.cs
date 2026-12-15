using System.Net;
using System.Net.Sockets;

namespace DemoAgent.Shared.Security;

/// <summary>
/// Which URLs a tenant may register for the platform to visit later (target apps, reset hooks, knowledge crawls).
/// Outside local/dev/test: https only, and no loopback, private, link-local or single-label hosts, so the crawler,
/// worker browser and hook caller cannot be pointed at internal services. This is a registration-time filter; the
/// services that fetch must re-check the resolved address (DNS rebinding) and refuse redirects to such hosts.
/// </summary>
public sealed class UrlPolicy(bool allowPrivate)
{
    public bool AllowPrivate => allowPrivate;

    public bool IsAllowed(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (allowPrivate)
        {
            return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        }

        return uri.Scheme == Uri.UriSchemeHttps && IsPublicHost(uri.IdnHost);
    }

    /// <summary>An allowlist glob such as <c>https://*.acme.com/**</c>: the host may start with <c>*.</c>, nothing broader.</summary>
    public bool IsAllowedGlob(string? glob)
    {
        if (string.IsNullOrWhiteSpace(glob))
        {
            return false;
        }

        var schemeEnd = glob.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
        {
            return false;
        }

        var rest = glob[(schemeEnd + 3)..];
        var hostEnd = rest.IndexOfAny(['/', '?', '#']);
        var authority = hostEnd < 0 ? rest : rest[..hostEnd];
        var host = authority.StartsWith("*.", StringComparison.Ordinal) ? authority[2..] : authority;
        if (host.Length == 0 || host.Contains('*', StringComparison.Ordinal))
        {
            return false;
        }

        return IsAllowed($"{glob[..schemeEnd]}://{host}/");
    }

    /// <summary>A host name or literal address that may be public: not localhost, not single-label, not a private IP.</summary>
    public static bool IsPublicHost(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IPAddress.TryParse(host.Trim('[', ']'), out var ip)
            ? IsPublicAddress(ip)
            : host.Contains('.', StringComparison.Ordinal);
    }

    /// <summary>
    /// A resolved address the platform may connect to outside local/dev/test: not loopback, unspecified, private,
    /// link-local, carrier-grade NAT, unique-local, multicast, documentation/benchmark/IETF ranges, and not an IPv6
    /// form that embeds an IPv4 address (mapped, compatible, NAT64, 6to4, Teredo), whose embedded address is checked
    /// instead. Fetchers check every resolved address (DNS rebinding).
    /// </summary>
    public static bool IsPublicAddress(IPAddress ip)
    {
        ArgumentNullException.ThrowIfNull(ip);
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return false;
        }

        return ip.AddressFamily == AddressFamily.InterNetworkV6 ? IsPublicV6(ip) : IsPublicV4(ip.GetAddressBytes());
    }

    private static bool IsPublicV6(IPAddress ip)
    {
        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast || ip.IsIPv6Teredo)
        {
            return false;
        }

        var b = ip.GetAddressBytes();
        var nat64 = b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b; // 64:ff9b::/96 and 64:ff9b:1::/48
        var sixToFour = b[0] == 0x20 && b[1] == 0x02; // 2002::/16
        var compatible = b.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0; // ::a.b.c.d (deprecated)
        return !(nat64 || sixToFour || compatible);
    }

    private static bool IsPublicV4(byte[] b) =>
        !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) // carrier-grade NAT
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2)) // IETF protocol assignments, TEST-NET-1
            || (b[0] == 198 && (b[1] == 18 || b[1] == 19)) // benchmarking
            || (b[0] == 198 && b[1] == 51 && b[2] == 100) // TEST-NET-2
            || (b[0] == 203 && b[1] == 0 && b[2] == 113)); // TEST-NET-3
}
