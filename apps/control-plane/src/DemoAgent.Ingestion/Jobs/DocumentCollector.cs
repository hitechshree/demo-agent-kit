using DemoAgent.Ingestion.Crawling;
using DemoAgent.Ingestion.Data;
using DemoAgent.Ingestion.Documents;
using DemoAgent.Ingestion.Parsing;
using DemoAgent.Shared.Security;
using DemoAgent.Shared.Storage;

namespace DemoAgent.Ingestion.Jobs;

/// <summary>Reads the documents of a source: crawls a website, reads a sitemap, or parses an uploaded file.</summary>
internal sealed class DocumentCollector(SiteCrawler crawler, SitemapReader sitemaps, IObjectStore objects, UrlPolicy urls,
    IngestionLimits limits, IDocumentParser? parser = null)
{
    private readonly IDocumentParser _parser = parser ?? new LocalDocumentParser();

    public async Task<CrawlResult> CollectAsync(SourceRecord source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Type == "file")
        {
            var document = await ReadFileAsync(source, ct).ConfigureAwait(false);
            return new CrawlResult(document.Sections.Count > 0 ? [document] : [], 0, null);
        }

        // Registration checked the URL already (Core.Api); checked again in case the policy or environment changed.
        if (!urls.IsAllowed(source.Uri) || !Uri.TryCreate(source.Uri, UriKind.Absolute, out var start))
        {
            throw new IngestionException("The source URL is not allowed.");
        }

        var scope = new CrawlScope(start, source.IncludeGlobs, source.ExcludeGlobs);
        var maxPages = Math.Clamp(source.MaxPages, 1, limits.MaxPagesCap);
        return source.Type switch
        {
            "url" => await crawler.CrawlAsync(start, scope, maxPages, limits.MaxCrawlBytes, ct).ConfigureAwait(false),
            "sitemap" => await sitemaps.ReadAsync(start, scope, maxPages, limits.MaxCrawlBytes, ct).ConfigureAwait(false),
            _ => throw new IngestionException("Unknown source type."),
        };
    }

    /// <summary>An uploaded file; the key must be under the tenant's own knowledge prefix.</summary>
    private async Task<ParsedDocument> ReadFileAsync(SourceRecord source, CancellationToken ct)
    {
        var prefix = $"tenant/{source.TenantId}/knowledge/";
        if (!source.Uri.StartsWith(prefix, StringComparison.Ordinal) || source.Uri.Contains("..", StringComparison.Ordinal))
        {
            throw new IngestionException("The uploaded file is not in the tenant's knowledge store.");
        }

        var format = DocumentKinds.FromExtension(source.Uri);
        if (format is DocumentKind.Unknown or DocumentKind.Html)
        {
            throw new IngestionException("Unsupported file type.");
        }

        var stream = await objects.GetAsync(source.Uri, ct).ConfigureAwait(false)
            ?? throw new IngestionException("The uploaded file is missing.");
        byte[] bytes;
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > limits.MaxFileBytes)
                {
                    throw new IngestionException("The file is too large.");
                }

                buffer.Write(chunk, 0, read);
            }

            bytes = buffer.ToArray();
        }

        // Local parsers run off the consumer thread; scans and images may go to Sarvam (ADR 0037).
        return await _parser.ParseAsync(new DocumentInput(source.TenantId, format, bytes, source.Uri, source.Title), ct)
            .ConfigureAwait(false);
    }
}
