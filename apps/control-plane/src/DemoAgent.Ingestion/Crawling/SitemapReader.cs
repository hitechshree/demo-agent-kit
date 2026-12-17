using System.Xml;
using DemoAgent.Ingestion.Documents;
using DemoAgent.Ingestion.Fetching;

namespace DemoAgent.Ingestion.Crawling;

/// <summary>
/// Reads a sitemap (or a sitemap index, up to <see cref="MaxSitemaps"/> child sitemaps on the same origin) and
/// ingests the listed pages within <see cref="CrawlScope"/>, up to <c>max_pages</c>. Pages are not followed further.
/// XML is read without DTDs or external entities.
/// </summary>
internal sealed class SitemapReader(IResourceFetcher fetcher)
{
    public const int MaxSitemaps = 10;
    private const string Namespace = "http://www.sitemaps.org/schemas/sitemap/0.9";

    public async Task<CrawlResult> ReadAsync(Uri sitemap, CrawlScope scope, int maxPages, long maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sitemap);
        ArgumentNullException.ThrowIfNull(scope);
        var pages = await PageUrlsAsync(sitemap, scope, maxPages, ct).ConfigureAwait(false);
        var documents = new List<ParsedDocument>();
        var failed = 0;
        string? firstError = null;
        long bytes = 0;
        foreach (var page in pages)
        {
            if (bytes >= maxBytes)
            {
                break;
            }

            try
            {
                var resource = await fetcher.FetchAsync(page, scope.SameOrigin, ct).ConfigureAwait(false);
                bytes += resource.Body.Length;
                var (document, _) = SiteCrawler.Read(resource, ct);
                if (document.Sections.Count > 0)
                {
                    documents.Add(document);
                }
            }
            catch (IngestionException ex)
            {
                failed++;
                firstError ??= ex.Message;
            }
        }

        return new CrawlResult(documents, failed, firstError);
    }

    private async Task<List<Uri>> PageUrlsAsync(Uri sitemap, CrawlScope scope, int maxPages, CancellationToken ct)
    {
        var pending = new Queue<Uri>([sitemap]);
        var visited = new HashSet<Uri>();
        var pages = new List<Uri>();
        var seen = new HashSet<Uri>();
        while (pending.Count > 0 && visited.Count < MaxSitemaps && pages.Count < maxPages)
        {
            var current = pending.Dequeue();
            if (!visited.Add(current))
            {
                continue;
            }

            var resource = await fetcher.FetchAsync(current, scope.SameOrigin, ct).ConfigureAwait(false);
            var (isIndex, locations) = Parse(resource.Body);
            foreach (var location in locations)
            {
                if (!Uri.TryCreate(location.Trim(), UriKind.Absolute, out var uri))
                {
                    continue;
                }

                uri = CrawlScope.Normalize(uri);
                if (isIndex && scope.SameOrigin(uri))
                {
                    pending.Enqueue(uri);
                }
                else if (!isIndex && scope.Allows(uri) && seen.Add(uri) && pages.Count < maxPages)
                {
                    pages.Add(uri);
                }
            }
        }

        return pages;
    }

    /// <summary>Whether the XML is a sitemap index, and its <c>loc</c> values.</summary>
    public static (bool IsIndex, List<string> Locations) Parse(byte[] xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, MaxCharactersInDocument = 50_000_000,
        };
        var locations = new List<string>();
        bool? isIndex = null;
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(xml), settings);
            reader.MoveToContent();
            while (!reader.EOF)
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    reader.Read();
                    continue;
                }

                if (isIndex is null)
                {
                    isIndex = reader.LocalName == "sitemapindex";
                    if (!isIndex.Value && reader.LocalName != "urlset")
                    {
                        throw new IngestionException("The sitemap is not a sitemaps.org urlset or sitemap index.");
                    }

                    reader.Read();
                }
                else if (reader.LocalName == "loc" && (reader.NamespaceURI.Length == 0 || reader.NamespaceURI == Namespace))
                {
                    locations.Add(reader.ReadElementContentAsString());
                }
                else
                {
                    reader.Read();
                }
            }
        }
        catch (XmlException ex)
        {
            throw new IngestionException("The sitemap is not valid XML.", ex);
        }

        return (isIndex ?? false, locations);
    }
}
