extern alias ingestion;
using System.Net;
using ingestion::DemoAgent.Ingestion;
using ingestion::DemoAgent.Ingestion.Fetching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace DemoAgent.UnitTests.Ingestion;

/// <summary>The crawler's HTTP rules against a real loopback server (no third-party sites).</summary>
public sealed class HttpResourceFetcherTests : IAsyncLifetime
{
    private WebApplication? _app;
    private Uri _base = new("http://127.0.0.1/");

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapGet("/page", () => Results.Content("<p>hello</p>", "text/html; charset=utf-8"));
        _app.MapGet("/redirect", () => Results.Redirect("/page"));
        _app.MapGet("/away", () => Results.Redirect("http://other.test/page"));
        _app.MapGet("/loop", () => Results.Redirect("/loop"));
        _app.MapGet("/missing", () => Results.NotFound());
        _app.MapGet("/big", () => Results.Text(new string('x', 5000), "text/plain"));
        _app.MapGet("/stream", async (HttpContext http) =>
        {
            http.Response.ContentType = "text/plain";
            for (var i = 0; i < 10; i++)
            {
                await http.Response.WriteAsync(new string('y', 1000));
            }
        });
        _app.MapGet("/slow", async (CancellationToken ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return "late";
        });
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _base = new Uri(address);
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    // The timeout covers the whole fetch (connect, server warm-up, redirects), so on a loaded machine a short budget
    // makes unrelated rule checks fail with "too long". Only the /slow case relies on the timeout firing.
    private static readonly TimeSpan GenerousTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(1);

    private static HttpResourceFetcher Fetcher(bool allowPrivate = true, TimeSpan? timeout = null) => new(new FetchLimits
    {
        AllowPrivateAddresses = allowPrivate, MaxBytes = 4096, Timeout = timeout ?? GenerousTimeout, MaxRedirects = 2,
    });

    private Uri At(string path) => new(_base, path);

    private bool SameServer(Uri uri) => uri.Authority == _base.Authority;

    [Fact]
    public async Task Fetches_html_and_follows_redirects_in_scope()
    {
        using var fetcher = Fetcher();

        var resource = await fetcher.FetchAsync(At("/redirect"), SameServer, default);

        Assert.Equal(At("/page"), resource.Uri);
        Assert.Equal("text/html", resource.MediaType);
        Assert.Equal("<p>hello</p>", System.Text.Encoding.UTF8.GetString(resource.Body));
    }

    [Theory]
    [InlineData("/away", "outside the allowed site")]
    [InlineData("/loop", "Too many redirects")]
    [InlineData("/missing", "HTTP 404")]
    [InlineData("/big", "too large")]
    [InlineData("/stream", "too large")]
    public async Task Refuses_what_breaks_the_rules(string path, string message)
    {
        using var fetcher = Fetcher();

        var error = await Assert.ThrowsAsync<IngestionException>(() => fetcher.FetchAsync(At(path), SameServer, default));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_slower_than_the_timeout_is_refused()
    {
        // /slow waits 5 s, far longer than the 1 s budget, so this stays deterministic under load.
        using var fetcher = Fetcher(timeout: ShortTimeout);

        var error = await Assert.ThrowsAsync<IngestionException>(() => fetcher.FetchAsync(At("/slow"), SameServer, default));

        Assert.Contains("too long", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Private_addresses_are_refused_outside_dev()
    {
        using var fetcher = Fetcher(allowPrivate: false);

        // http and loopback both fail the production URL policy before any connection.
        await Assert.ThrowsAsync<IngestionException>(() => fetcher.FetchAsync(At("/page"), SameServer, default));
    }

    [Fact]
    public async Task A_public_name_that_resolves_to_loopback_is_refused_at_connect_time()
    {
        // DNS rebinding: the name passes the URL policy, but its only address is loopback.
        using var fetcher = new HttpResourceFetcher(
            new FetchLimits { AllowPrivateAddresses = false, Timeout = TimeSpan.FromSeconds(2) },
            (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        var uri = new Uri($"https://docs.public-example.com:{_base.Port}/page");

        var error = await Assert.ThrowsAsync<IngestionException>(() => fetcher.FetchAsync(uri, _ => true, default));

        Assert.Equal("The page could not be reached.", error.Message);
        var messages = new List<string>();
        for (Exception? e = error.InnerException; e is not null; e = e.InnerException)
        {
            messages.Add(e.Message);
        }

        Assert.Contains(messages, m => m.Contains("may not use", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancellation_by_the_caller_is_not_reported_as_a_timeout()
    {
        using var fetcher = Fetcher();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetcher.FetchAsync(At("/slow"), SameServer, cts.Token));
    }

}
