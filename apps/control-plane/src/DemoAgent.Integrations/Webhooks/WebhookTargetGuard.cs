using System.Net;
using System.Net.Sockets;
using DemoAgent.Shared.Security;

namespace DemoAgent.Integrations.Webhooks;

/// <summary>
/// SSRF guard for tenant webhook URLs. Registration (Core.Api) already requires public https; at send time this
/// re-checks the URL and, in the socket connect callback, resolves the host and connects only to public addresses
/// (so DNS rebinding cannot reach loopback, private, link-local or metadata addresses). Redirects are never followed
/// (handler setting). <paramref name="allowPrivate"/> (local/dev/test only) admits http and private targets.
/// </summary>
public sealed class WebhookTargetGuard(bool allowPrivate)
{
    public bool AllowPrivate => allowPrivate;

    /// <summary>Null when the URL may be called, else why not.</summary>
    public string? CheckUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "invalid URL";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return "credentials in URL";
        }

        if (uri.Scheme != Uri.UriSchemeHttps && !(allowPrivate && uri.Scheme == Uri.UriSchemeHttp))
        {
            return "https required";
        }

        if (!allowPrivate && IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out var literal) && !NetworkAddresses.IsPublic(literal))
        {
            return "address not allowed";
        }

        return null;
    }

    /// <summary>The addresses to connect to: public ones only (all of them when private targets are allowed).</summary>
    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var allowed = allowPrivate ? addresses : addresses.Where(NetworkAddresses.IsPublic).ToArray();
        return allowed.Length > 0
            ? allowed
            : throw new HttpRequestException(HttpRequestError.ConnectionError, "Webhook host resolves to no allowed address.");
    }

    /// <summary><see cref="SocketsHttpHandler.ConnectCallback"/>: connect to a checked address, never the raw host name.</summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var addresses = await ResolveAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The primary handler for the webhook HttpClient.</summary>
    public SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = ConnectAsync,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    };
}
