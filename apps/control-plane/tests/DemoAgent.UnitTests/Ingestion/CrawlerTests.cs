extern alias ingestion;
using System.Text;
using ingestion::DemoAgent.Ingestion;
using ingestion::DemoAgent.Ingestion.Crawling;
using ingestion::DemoAgent.Ingestion.Fetching;

namespace DemoAgent.UnitTests.Ingestion;

public sealed class CrawlerTests
{
    private const string Base = "http://site.test";

    private static string Site(string file) =>
        File.ReadAllText(SampleDocuments.DataPath("site", file)).Replace("{base}", Base, StringComparison.Ordinal);

    private static FakeFetcher SiteFetcher() => new FakeFetcher()
        .Add(Base + "/index.html", "text/html", Site("index.html"))
        .Add(Base + "/pricing.html", "text/html", Site("pricing.html"))
        .Add(Base + "/security.html", "text/html", Site("security.html"))
        .Add(Base + "/private/admin.html", "text/html", Site("private-admin.html"))
        .Add(Base + "/sitemap.xml", "application/xml", Site("sitemap.xml"));

    [Fact]
    public async Task Crawl_follows_same_origin_links_within_globs()
    {
        var fetcher = SiteFetcher();
        var start = new Uri(Base + "/index.html");
        var scope = new CrawlScope(start, [], ["/private/**"]);

        var result = await new SiteCrawler(fetcher).CrawlAsync(start, scope, 10, long.MaxValue, default);

        Assert.Equal<string?>(["Acme Ledger", "Pricing - Acme Ledger", "Security - Acme Ledger"], result.Documents.Select(d => d.Title));
        Assert.Equal(0, result.Failed);
        Assert.DoesNotContain(fetcher.Requested, u => u.AbsolutePath.StartsWith("/private", StringComparison.Ordinal));
        Assert.DoesNotContain(fetcher.Requested, u => u.Host == "elsewhere.example");
        Assert.Equal(3, fetcher.Requested.Count); // pricing links back to index: fetched once
    }

    [Fact]
    public async Task Crawl_stops_at_max_pages_and_counts_failures()
    {
        var fetcher = new FakeFetcher()
            .Add(Base + "/", "text/html", "<main><p>Home</p><a href=\"/a\">a</a><a href=\"/b\">b</a><a href=\"/c\">c</a></main>")
            .Add(Base + "/b", "text/plain", "Plain page b.");

        var result = await new SiteCrawler(fetcher).CrawlAsync(new Uri(Base + "/"), new CrawlScope(new Uri(Base + "/"), [], []), 3, long.MaxValue, default);

        Assert.Equal(3, fetcher.Requested.Count);
        Assert.Equal(2, result.Documents.Count);
        Assert.Equal(1, result.Failed);
        Assert.Equal("HTTP 404.", result.FirstError);
    }

    [Fact]
    public async Task Unsupported_content_is_a_failure_not_a_document()
    {
        var fetcher = new FakeFetcher().Add(Base + "/img", "image/png", [1, 2, 3]);

        var result = await new SiteCrawler(fetcher).CrawlAsync(new Uri(Base + "/img"), new CrawlScope(new Uri(Base + "/img"), [], []), 5, long.MaxValue, default);

        Assert.Empty(result.Documents);
        Assert.Equal("Unsupported content type.", result.FirstError);
    }

    [Fact]
    public async Task Linked_files_are_parsed_by_extension_when_the_media_type_is_generic()
    {
        var pdf = SampleDocuments.Pdf("Linked brochure text.");
        var fetcher = new FakeFetcher()
            .Add(Base + "/", "text/html", "<main><p>Home</p><a href=\"/brochure.pdf\">pdf</a></main>")
            .Add(Base + "/brochure.pdf", "application/octet-stream", pdf);

        var result = await new SiteCrawler(fetcher).CrawlAsync(new Uri(Base + "/"), new CrawlScope(new Uri(Base + "/"), [], []), 5, long.MaxValue, default);

        Assert.Contains(result.Documents, d => d.Sections.Any(s => s.Text.Contains("Linked brochure", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Sitemap_lists_pages_on_its_origin_only()
    {
        var fetcher = SiteFetcher();
        var sitemap = new Uri(Base + "/sitemap.xml");

        var result = await new SitemapReader(fetcher).ReadAsync(sitemap, new CrawlScope(sitemap, [], []), 10, long.MaxValue, default);

        Assert.Equal<string?>(["Pricing - Acme Ledger", "Security - Acme Ledger"], result.Documents.Select(d => d.Title));
        Assert.DoesNotContain(fetcher.Requested, u => u.Host == "elsewhere.example");
    }

    [Fact]
    public async Task Sitemap_index_is_followed_and_page_failures_are_counted()
    {
        var fetcher = new FakeFetcher()
            .Add(Base + "/index.xml", "application/xml", $"""
                <sitemapindex xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">
                  <sitemap><loc>{Base}/a.xml</loc></sitemap><sitemap><loc>https://other.test/b.xml</loc></sitemap>
                </sitemapindex>
                """)
            .Add(Base + "/a.xml", "application/xml",
                $"<urlset><url><loc>{Base}/p1</loc></url><url><loc>{Base}/p2</loc></url><url><loc>not a url</loc></url></urlset>")
            .Add(Base + "/p1", "text/plain", "Page one text.");
        var index = new Uri(Base + "/index.xml");

        var result = await new SitemapReader(fetcher).ReadAsync(index, new CrawlScope(index, [], []), 1, long.MaxValue, default);

        Assert.Single(result.Documents);
        Assert.Equal(0, result.Failed);
        Assert.DoesNotContain(fetcher.Requested, u => u.Host == "other.test");
        Assert.DoesNotContain(new Uri(Base + "/p2"), fetcher.Requested);
    }

    [Theory]
    [InlineData("<html/>", "not a sitemaps.org")]
    [InlineData("<urlset><loc>", "not valid XML")]
    [InlineData("<!DOCTYPE x [<!ENTITY e \"boom\">]><urlset><url><loc>&e;</loc></url></urlset>", "not valid XML")]
    public void Bad_sitemaps_are_rejected(string xml, string message)
    {
        var error = Assert.Throws<IngestionException>(() => SitemapReader.Parse(Encoding.UTF8.GetBytes(xml)));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/docs/**", "http://site.test/docs/a/b", true)]
    [InlineData("/docs/*", "http://site.test/docs/a/b", false)]
    [InlineData("/docs/*", "http://site.test/docs/a", true)]
    [InlineData("http://site.test/blog/**", "http://SITE.test/blog/x", true)]
    [InlineData("/a?b", "http://site.test/a?b", true)]
    [InlineData("/a?b", "http://site.test/ab", false)]
    public void Url_globs_match_paths_or_absolute_urls(string glob, string url, bool expected) =>
        Assert.Equal(expected, new UrlGlob(glob).IsMatch(new Uri(url)));

    [Fact]
    public void Scope_is_same_origin_with_include_and_exclude()
    {
        var start = new Uri("http://site.test/start");
        var scope = new CrawlScope(start, ["/docs/**", " "], ["/docs/internal/**"]);

        Assert.True(scope.Allows(new Uri("http://site.test/start#top")));
        Assert.True(scope.Allows(new Uri("http://site.test/docs/a")));
        Assert.False(scope.Allows(new Uri("http://site.test/blog/a")));
        Assert.False(scope.Allows(new Uri("http://site.test/docs/internal/a")));
        Assert.False(scope.Allows(new Uri("https://site.test/docs/a")));
        Assert.False(scope.Allows(new Uri("http://site.test:8080/docs/a")));
        Assert.False(scope.Allows(new Uri("http://evil.test/docs/a")));
    }

    [Fact]
    public async Task Crawl_stops_when_the_byte_budget_is_used()
    {
        var fetcher = SiteFetcher();
        var start = new Uri(Base + "/index.html");

        var result = await new SiteCrawler(fetcher).CrawlAsync(start, new CrawlScope(start, [], []), 10, 1, default);

        Assert.Single(fetcher.Requested);
        Assert.Single(result.Documents);
    }

    [Fact]
    public async Task Sitemap_stops_when_the_byte_budget_is_used()
    {
        var fetcher = SiteFetcher();
        var sitemap = new Uri(Base + "/sitemap.xml");

        var result = await new SitemapReader(fetcher).ReadAsync(sitemap, new CrawlScope(sitemap, [], []), 10, 1, default);

        Assert.Single(result.Documents);
    }
}
