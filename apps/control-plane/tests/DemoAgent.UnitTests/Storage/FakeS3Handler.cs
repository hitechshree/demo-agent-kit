using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Xml.Linq;
using Amazon.Runtime;

namespace DemoAgent.UnitTests.Storage;

/// <summary>
/// A tiny in-memory S3 behind an <see cref="HttpMessageHandler"/>: path-style PUT/GET/DELETE object, ListObjectsV2 with
/// continuation tokens (<see cref="PageLimit"/> keys per page) and multi-object delete. Records every request.
/// </summary>
internal sealed class FakeS3Handler : HttpMessageHandler
{
    private static readonly XNamespace Ns = "http://s3.amazonaws.com/doc/2006-03-01/";

    public ConcurrentDictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

    public List<HttpRequestMessage> Requests { get; } = [];

    public int PageLimit { get; set; } = 1000;

    public HttpStatusCode? FailWith { get; set; }

    public bool ThrowNetworkError { get; set; }

    /// <summary>Simulates an HTTP client timeout (TaskCanceledException not caused by the caller's token).</summary>
    public bool ThrowTimeout { get; set; }

    public HashSet<string> DenyDelete { get; } = new(StringComparer.Ordinal);

    public sealed class Factory(FakeS3Handler handler) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(handler, disposeHandler: false);

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;

        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => true;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (ThrowNetworkError)
        {
            throw new HttpRequestException("connection refused");
        }

        if (ThrowTimeout)
        {
            throw new TaskCanceledException("timed out", new TimeoutException());
        }

        if (FailWith is { } status)
        {
            return Xml(status, new XElement("Error", new XElement("Code", "InternalError"), new XElement("Message", "boom")));
        }

        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath.TrimStart('/'));
        var slash = path.IndexOf('/', StringComparison.Ordinal);
        var key = slash < 0 ? "" : path[(slash + 1)..];
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);

        return (request.Method.Method, key.Length > 0) switch
        {
            ("PUT", true) => Put(key, request, body),
            ("GET", true) => Get(key),
            ("DELETE", true) => Delete(key),
            ("GET", false) => List(query),
            ("POST", false) when request.RequestUri.Query.Contains("delete", StringComparison.Ordinal) => DeleteMany(body),
            _ => new HttpResponseMessage(HttpStatusCode.NotImplemented),
        };
    }

    private HttpResponseMessage Put(string key, HttpRequestMessage request, byte[] body)
    {
        var chunked = request.Headers.TryGetValues("x-amz-content-sha256", out var sha) && sha.First().StartsWith("STREAMING", StringComparison.Ordinal);
        Objects[key] = chunked ? Dechunk(body) : body;
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(ETag(Objects[key]));
        return response;
    }

    private HttpResponseMessage Get(string key)
    {
        if (!Objects.TryGetValue(key, out var data))
        {
            return Xml(HttpStatusCode.NotFound, new XElement("Error", new XElement("Code", "NoSuchKey"), new XElement("Message", "missing")));
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        response.Content.Headers.LastModified = DateTimeOffset.UtcNow;
        response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(ETag(data));
        return response;
    }

#pragma warning disable CA5351 // S3 ETags are MD5 of the content
    private static string ETag(byte[] data) => $"\"{Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(data))}\"";
#pragma warning restore CA5351

    private HttpResponseMessage Delete(string key)
    {
        Objects.TryRemove(key, out _);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    private HttpResponseMessage List(System.Collections.Specialized.NameValueCollection query)
    {
        var prefix = query["prefix"] ?? "";
        var start = int.TryParse(query["continuation-token"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;
        var startAfter = query["start-after"];
        var keys = Objects.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)
                && (startAfter is null || string.CompareOrdinal(k, startAfter) > 0))
            .Order(StringComparer.Ordinal).ToList();
        var page = keys.Skip(start).Take(PageLimit).ToList();
        var truncated = start + page.Count < keys.Count;
        var root = new XElement(Ns + "ListBucketResult",
            new XElement(Ns + "Name", "bucket"), new XElement(Ns + "Prefix", prefix),
            new XElement(Ns + "KeyCount", page.Count), new XElement(Ns + "MaxKeys", 1000),
            new XElement(Ns + "IsTruncated", truncated ? "true" : "false"),
            truncated ? new XElement(Ns + "NextContinuationToken", (start + page.Count).ToString(CultureInfo.InvariantCulture)) : null,
            page.Select(k => new XElement(Ns + "Contents", new XElement(Ns + "Key", k),
                new XElement(Ns + "LastModified", "2026-12-01T10:00:00.000Z"), new XElement(Ns + "ETag", ETag(Objects[k])),
                new XElement(Ns + "Size", Objects[k].Length), new XElement(Ns + "StorageClass", "STANDARD"))));
        return Xml(HttpStatusCode.OK, root);
    }

    private HttpResponseMessage DeleteMany(byte[] body)
    {
        var doc = XDocument.Parse(Encoding.UTF8.GetString(body));
        var result = new XElement(Ns + "DeleteResult");
        foreach (var key in doc.Descendants().Where(e => e.Name.LocalName == "Key").Select(e => e.Value))
        {
            if (DenyDelete.Contains(key))
            {
                result.Add(new XElement(Ns + "Error", new XElement(Ns + "Key", key), new XElement(Ns + "Code", "AccessDenied"),
                    new XElement(Ns + "Message", "denied")));
                continue;
            }

            Objects.TryRemove(key, out _);
        }

        return Xml(HttpStatusCode.OK, result);
    }

    private static HttpResponseMessage Xml(HttpStatusCode status, XElement root) => new(status)
    {
        Content = new StringContent("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + root, Encoding.UTF8, "application/xml"),
    };

    /// <summary>Decodes an aws-chunked body: <c>hex-size;chunk-signature=...\r\n data \r\n</c> ... <c>0;...</c>.</summary>
    private static byte[] Dechunk(byte[] body)
    {
        using var output = new MemoryStream();
        var position = 0;
        while (position < body.Length)
        {
            var lineEnd = Array.IndexOf(body, (byte)'\n', position);
            var header = Encoding.ASCII.GetString(body, position, lineEnd - position).TrimEnd('\r');
            var size = int.Parse(header.Split(';')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            position = lineEnd + 1;
            if (size == 0)
            {
                break;
            }

            output.Write(body, position, size);
            position += size + 2;
        }

        return output.ToArray();
    }
}
