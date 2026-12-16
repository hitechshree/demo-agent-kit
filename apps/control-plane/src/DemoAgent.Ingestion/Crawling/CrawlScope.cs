namespace DemoAgent.Ingestion.Crawling;

/// <summary>
/// Which URLs a crawl may fetch (allowlist, ADR 0017): the start URL's own origin (scheme, host and port) only, then
/// the source's include globs (if any) and never its exclude globs. The start URL itself is always allowed so a
/// narrow include list can still begin from a landing page.
/// </summary>
internal sealed class CrawlScope
{
    private readonly Uri _start;
    private readonly UrlGlob[] _include;
    private readonly UrlGlob[] _exclude;

    public CrawlScope(Uri start, IEnumerable<string> include, IEnumerable<string> exclude)
    {
        ArgumentNullException.ThrowIfNull(start);
        _start = start;
        _include = [.. include.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => new UrlGlob(g))];
        _exclude = [.. exclude.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => new UrlGlob(g))];
    }

    /// <summary>Same origin as the start URL; redirects and sitemap files must stay there.</summary>
    public bool SameOrigin(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsAbsoluteUri && Uri.Compare(uri, _start, UriComponents.SchemeAndServer, UriFormat.Unescaped,
            StringComparison.OrdinalIgnoreCase) == 0;
    }

    /// <summary>A page the crawl may ingest and follow.</summary>
    public bool Allows(Uri uri)
    {
        if (!SameOrigin(uri) || _exclude.Any(g => g.IsMatch(uri)))
        {
            return false;
        }

        return _include.Length == 0 || _include.Any(g => g.IsMatch(uri)) || Normalize(uri) == Normalize(_start);
    }

    public static Uri Normalize(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return new UriBuilder(uri) { Fragment = string.Empty }.Uri;
    }
}
