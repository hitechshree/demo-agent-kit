using System.Net;
using System.Net.Sockets;
using DemoAgent.Shared.Security;

namespace DemoAgent.Ingestion.Fetching;

/// <summary>
/// The crawler's HTTP client (SSRF rules, ADR 0017): no proxy, no automatic redirects (each hop is re-checked against
/// the crawl scope and <see cref="UrlPolicy"/>), every resolved address re-checked at connect time (DNS rebinding),
/// a per-request timeout, and a body cap that also bounds decompressed content.
/// </summary>
internal sealed class HttpResourceFetcher : IResourceFetcher, IDisposable
{
    public const string UserAgent = "DemoAgentIngestion/1.0 (+knowledge crawler)";
    private readonly HttpClient _http;
    private readonly FetchLimits _limits;
    private readonly UrlPolicy _urls;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;

    public HttpResourceFetcher(FetchLimits limits)
        : this(limits, null)
    {
    }

    /// <summary>Tests replace DNS resolution to check the connect-time address rule.</summary>
    internal HttpResourceFetcher(FetchLimits limits, Func<string, CancellationToken, Task<IPAddress[]>>? resolve)
    {
        ArgumentNullException.ThrowIfNull(limits);
        _limits = limits;
        _resolve = resolve ?? Dns.GetHostAddressesAsync;
        _urls = new UrlPolicy(limits.AllowPrivateAddresses);
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = ConnectAsync,
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
    }

    public async Task<FetchedResource> FetchAsync(Uri uri, Func<Uri, bool> inScope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(inScope);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_limits.Timeout);
        var current = uri;
        try
        {
            for (var hop = 0; hop <= _limits.MaxRedirects; hop++)
            {
                if (!_urls.IsAllowed(current.AbsoluteUri) || !inScope(current))
                {
                    throw new IngestionException("A page or redirect pointed outside the allowed site.");
                }

                using var response = await _http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if (IsRedirect(response.StatusCode))
                {
                    current = response.Headers.Location is { } location
                        ? new Uri(current, location)
                        : throw new IngestionException("A redirect had no location.");
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new IngestionException($"HTTP {(int)response.StatusCode}.");
                }

                var body = await ReadAsync(response.Content, timeout.Token).ConfigureAwait(false);
                return new FetchedResource(current, response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant(), body);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IngestionException("The page took too long to load.");
        }
        catch (HttpRequestException ex)
        {
            throw new IngestionException("The page could not be reached.", ex);
        }

        throw new IngestionException("Too many redirects.");
    }

    public void Dispose() => _http.Dispose();

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private async Task<byte[]> ReadAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength > _limits.MaxBytes)
        {
            throw new IngestionException("The page is too large.");
        }

        var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > _limits.MaxBytes)
                {
                    throw new IngestionException("The page is too large.");
                }

                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }
    }

    /// <summary>Resolves the host and connects only to addresses the policy allows.</summary>
    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal)
            ? [literal]
            : await _resolve(host, ct).ConfigureAwait(false);
        var allowed = addresses.Where(a => _limits.AllowPrivateAddresses || UrlPolicy.IsPublicAddress(a)).ToArray();
        if (allowed.Length == 0)
        {
            throw new HttpRequestException("The host resolves only to addresses the crawler may not use.");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
