using System.Net;
using System.Net.Sockets;

namespace DemoAgent.Core.Api.Api;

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

    internal static bool IsPublicHost(string host)
    {
        if (host.Length == 0 || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            return host.Contains('.', StringComparison.Ordinal);
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal);
        }

        var b = ip.GetAddressBytes();
        return !(b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) || b[0] == 0);
    }
}
