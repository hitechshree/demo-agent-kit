using DemoAgent.Ingestion.Documents;
using DemoAgent.Ingestion.Fetching;
using DemoAgent.Ingestion.Parsing;

namespace DemoAgent.Ingestion.Crawling;

/// <summary>
/// Crawls a website breadth-first from its start URL within <see cref="CrawlScope"/>, up to <c>max_pages</c> fetched
/// pages, one request at a time. HTML pages contribute text and links; linked pdf/docx/pptx/md/txt files are parsed
/// too. Robots.txt is not read: tenants register their own sites (ADR 0017).
/// </summary>
internal sealed class SiteCrawler(IResourceFetcher fetcher)
{
    public async Task<CrawlResult> CrawlAsync(Uri start, CrawlScope scope, int maxPages, long maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(scope);
        var queue = new Queue<Uri>([CrawlScope.Normalize(start)]);
        var seen = new HashSet<Uri>(queue);
        var documents = new List<ParsedDocument>();
        var failed = 0;
        string? firstError = null;
        var fetched = 0;
        long bytes = 0;
        while (queue.Count > 0 && fetched < maxPages && bytes < maxBytes)
        {
            var uri = queue.Dequeue();
            fetched++;
            try
            {
                var resource = await fetcher.FetchAsync(uri, scope.SameOrigin, ct).ConfigureAwait(false);
                bytes += resource.Body.Length;
                var (document, links) = Read(resource, ct);
                if (document.Sections.Count > 0)
                {
                    documents.Add(document);
                }

                foreach (var link in links.Select(CrawlScope.Normalize).Where(l => scope.Allows(l) && seen.Add(l)))
                {
                    queue.Enqueue(link);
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

    /// <summary>Parses one fetched resource; non-HTML documents have no links.</summary>
    public static (ParsedDocument Document, IReadOnlyList<Uri> Links) Read(FetchedResource resource, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var format = DocumentKinds.FromMediaType(resource.MediaType);
        if (format == DocumentKind.Unknown)
        {
            format = DocumentKinds.FromExtension(resource.Uri.AbsolutePath);
        }

        if (format == DocumentKind.Html)
        {
            var page = HtmlDocumentParser.Parse(DocumentParser.Decode(resource.Body), resource.Uri);
            return (page.Document, page.Links);
        }

        return format == DocumentKind.Unknown
            ? throw new IngestionException("Unsupported content type.")
            : (DocumentParser.Parse(format, resource.Body, resource.Uri, null, ct), []);
    }
}
