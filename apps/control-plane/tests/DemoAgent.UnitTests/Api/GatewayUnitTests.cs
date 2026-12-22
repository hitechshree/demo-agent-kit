extern alias gateway;

using DemoAgent.Shared.Redis;
using System.Net;
using System.Security.Claims;
using DemoAgent.Core.Api.Sessions;
using DemoAgent.Shared.Security;
using gateway::DemoAgent.Gateway;
using gateway::DemoAgent.Gateway.Pages;
using gateway::DemoAgent.Gateway.RateLimiting;
using gateway::DemoAgent.Gateway.Routing;
using gateway::DemoAgent.Gateway.Widget;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;

namespace DemoAgent.UnitTests.Api;

public sealed class GatewayUnitTests
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task In_memory_window_allows_the_limit_and_slides()
    {
        var clock = new ManualClock();
        var limiter = new InMemorySlidingWindowLimiter(clock);
        var window = TimeSpan.FromMinutes(1);
        Assert.True((await limiter.HitAsync("k", 2, window, default)).Allowed);
        clock.Now += TimeSpan.FromSeconds(20);
        Assert.True((await limiter.HitAsync("k", 2, window, default)).Allowed);
        var refused = await limiter.HitAsync("k", 2, window, default);
        Assert.False(refused.Allowed);
        Assert.Equal(TimeSpan.FromSeconds(40), refused.RetryAfter);
        Assert.True((await limiter.HitAsync("other", 2, window, default)).Allowed);
        clock.Now += TimeSpan.FromSeconds(41);
        Assert.True((await limiter.HitAsync("k", 2, window, default)).Allowed);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => limiter.HitAsync("k", 0, window, default));
    }

    [Fact]
    public async Task In_memory_window_sweeps_idle_keys()
    {
        var clock = new ManualClock();
        var limiter = new InMemorySlidingWindowLimiter(clock);
        for (var i = 0; i < 1100; i++)
        {
            await limiter.HitAsync("k" + i, 5, TimeSpan.FromSeconds(1), default);
            clock.Now += TimeSpan.FromMilliseconds(10);
        }

        Assert.True((await limiter.HitAsync("k0", 1, TimeSpan.FromSeconds(1), default)).Allowed);
    }

    [Fact]
    public async Task In_memory_sweep_keeps_each_keys_own_window()
    {
        var clock = new ManualClock();
        var limiter = new InMemorySlidingWindowLimiter(clock);
        Assert.True((await limiter.HitAsync("sessions:a", 1, TimeSpan.FromHours(1), default)).Allowed);
        clock.Now += TimeSpan.FromMinutes(5);
        for (var i = 0; i < 1100; i++)
        {
            await limiter.HitAsync("hooks:x", 100000, TimeSpan.FromSeconds(1), default);
        }

        Assert.False((await limiter.HitAsync("sessions:a", 1, TimeSpan.FromHours(1), default)).Allowed);
    }

    [Fact]
    public async Task In_memory_window_is_exact_under_concurrency()
    {
        var limiter = new InMemorySlidingWindowLimiter(TimeProvider.System);
        var results = await Task.WhenAll(Enumerable.Range(0, 4000).Select(i =>
            Task.Run(() => limiter.HitAsync(i % 2 == 0 ? "k" : "k" + i, 10, TimeSpan.FromMinutes(1), default))));
        Assert.Equal(10 + 2000, results.Count(r => r.Allowed));
    }

    private sealed class BrokenLimiter : ISlidingWindowLimiter
    {
        public int Calls { get; private set; }

        public Task<RateLimitDecision> HitAsync(string key, int limit, TimeSpan window, CancellationToken ct)
        {
            Calls++;
            throw new TimeoutException("down");
        }
    }

    [Fact]
    public async Task Gate_falls_back_to_local_limits_and_skips_the_broken_limiter()
    {
        var clock = new ManualClock();
        var broken = new BrokenLimiter();
        var gate = new RateLimitGate(broken, clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<RateLimitGate>.Instance);
        var policy = new RatePolicy("sessions", "sessions:x", 1, TimeSpan.FromHours(1));
        Assert.True(await gate.AllowAsync(Request("POST", "/v1/sessions"), policy));
        var refused = Request("POST", "/v1/sessions");
        refused.RequestServices = new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddLogging()
            .AddProblemDetails().BuildServiceProvider();
        refused.Response.Body = new MemoryStream();
        Assert.False(await gate.AllowAsync(refused, policy));
        Assert.Equal(429, refused.Response.StatusCode);
        Assert.Equal(1, broken.Calls);
        clock.Now += RateLimitGate.BreakerOpenFor + TimeSpan.FromSeconds(1);
        var again = Request("POST", "/v1/sessions");
        again.RequestServices = refused.RequestServices;
        again.Response.Body = new MemoryStream();
        Assert.False(await gate.AllowAsync(again, policy));
        Assert.Equal(2, broken.Calls);
    }

    [Theory]
    [InlineData("198.51.100.7", "198.51.100.7")]
    [InlineData("::ffff:198.51.100.7", "198.51.100.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    public void Addresses_are_grouped_before_hashing(string address, string group)
    {
        Assert.Equal(group, IpHasher.Group(IPAddress.Parse(address)));
        var hasher = new IpHasher("k");
        Assert.Equal(hasher.Hash(IPAddress.Parse("2001:db8:1:2::1")), hasher.Hash(IPAddress.Parse("2001:db8:1:2:ffff::9")));
    }

    [Theory]
    [InlineData("/v1/sessions", 65536L)]
    [InlineData("/v1/sessions/", 65536L)]
    [InlineData("/v1/hooks/slack", 1048576L)]
    [InlineData("/v1/meetings/bots", 65536L)]
    [InlineData("/v1/meetings/bots/", 65536L)]
    [InlineData("/v1/meetings/bots/123/leave", null)]
    [InlineData("/v1/apps", null)]
    public void Anonymous_entry_points_have_small_body_limits(string path, long? expected) =>
        Assert.Equal(expected, GatewayPaths.MaxBodyBytes(path));

    [Theory]
    [InlineData("redis://redis:6379/0", "redis:6379", 0, false, null)]
    [InlineData("redis://localhost", "localhost:6379", null, false, null)]
    [InlineData("rediss://:p%40ss@cache.example.com:6380/3", "cache.example.com:6380", 3, true, "p@ss")]
    [InlineData("redis://user:pw@h:1/", "h:1", null, false, "pw")]
    public void Redis_urls_parse(string url, string endpoint, int? db, bool tls, string? password)
    {
        var options = RedisUrl.Parse(url);
        Assert.Equal(endpoint, options.EndPoints.Single().ToString()?.Replace("Unspecified/", "", StringComparison.Ordinal));
        Assert.Equal(db, options.DefaultDatabase);
        Assert.Equal(tls, options.Ssl);
        Assert.Equal(password, options.Password);
        Assert.False(options.AbortOnConnectFail);
    }

    [Theory]
    [InlineData("http://redis:6379")]
    [InlineData("redis://redis:6379/99")]
    [InlineData("redis:///0")]
    [InlineData("nonsense")]
    public void Bad_redis_urls_are_rejected(string url) => Assert.Throws<FormatException>(() => RedisUrl.Parse(url));

    private static DefaultHttpContext Request(string method, string path, ClaimsPrincipal? user = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        http.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.7");
        if (user is not null)
        {
            http.User = user;
        }

        return http;
    }

    [Fact]
    public void Rate_policies_follow_the_spec()
    {
        var options = new GatewayOptions();
        var hasher = new IpHasher("k");
        var sessions = RateLimitMiddleware.Select(Request("POST", "/v1/sessions"), options, hasher);
        Assert.Equal(("sessions", 10, TimeSpan.FromHours(1)), (sessions!.Name, sessions.Limit, sessions.Window));
        Assert.DoesNotContain("198.51.100.7", sessions.Key, StringComparison.Ordinal);

        var hook = RateLimitMiddleware.Select(Request("POST", "/v1/hooks/Meeting-Provider"), options, hasher);
        Assert.Equal(("hooks:meeting-provider:unsigned", 5, TimeSpan.FromSeconds(1)), (hook!.Key, hook.Limit, hook.Window));
        Assert.Equal("hooks:other", RateLimitMiddleware.Select(Request("POST", "/v1/hooks/" + new string('x', 50)), options, hasher)!.Key);
        Assert.Equal("hooks:other", RateLimitMiddleware.Select(Request("POST", "/v1/hooks/stripe"), options, hasher)!.Key);
        Assert.Equal("sessions", RateLimitMiddleware.Select(Request("POST", "/V1/Sessions/"), options, hasher)!.Name);
        Assert.Null(RateLimitMiddleware.SelectClient(Request("GET", "/health/ready"), options, hasher));
        Assert.Equal(600, RateLimitMiddleware.SelectClient(Request("GET", "/d/x/y"), options, hasher)!.Limit);

        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "u1"), new Claim("tenant_id", "t1")], "test"));
        var admin = RateLimitMiddleware.Select(Request("GET", "/v1/apps", user), options, hasher);
        Assert.Equal(("admin:t1:u1", 600, TimeSpan.FromMinutes(1)), (admin!.Key, admin.Limit, admin.Window));

        var widgetJoin = Request("POST", "/v1/meetings/bots");
        widgetJoin.Request.Headers["X-Widget-Key"] = "pk_test_x";
        var join = RateLimitMiddleware.Select(widgetJoin, options, hasher);
        Assert.Equal(("widget-meetings", 5, TimeSpan.FromDays(1)), (join!.Name, join.Limit, join.Window));
        Assert.DoesNotContain("198.51.100.7", join.Key, StringComparison.Ordinal);
        Assert.Equal("admin", RateLimitMiddleware.Select(Request("POST", "/v1/meetings/bots", user), options, hasher)!.Name);

        Assert.Null(RateLimitMiddleware.Select(Request("GET", "/v1/apps"), options, hasher));
        Assert.Null(RateLimitMiddleware.Select(Request("GET", "/stage/index.html"), options, hasher));
    }

    [Theory]
    [InlineData("https://www.acme.com", true)]
    [InlineData("http://localhost:4200", true)]
    [InlineData("https://www.acme.com/", false)]
    [InlineData("https://www.acme.com/page", false)]
    [InlineData("https://u:p@www.acme.com", false)]
    [InlineData("null", false)]
    [InlineData("file://x", false)]
    [InlineData("", false)]
    public void Origins_must_be_serialized_web_origins(string value, bool valid) =>
        Assert.Equal(valid, WidgetSessionMiddleware.IsOrigin(value));

    [Fact]
    public void Link_page_encodes_its_values()
    {
        var html = LinkPage.Page("acme", "a\"><script>");
        Assert.DoesNotContain("<script>\"", html, StringComparison.Ordinal);
        Assert.Contains("&quot;&gt;&lt;script&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Routes_protect_everything_but_the_public_entry_points()
    {
        var routes = GatewayRoutes.Routes().ToDictionary(r => r.RouteId);
        Assert.Equal(GatewayRoutes.SignedInPolicy, routes["api"].AuthorizationPolicy);
        Assert.Equal(GatewayRoutes.SignedInPolicy, routes["meetings"].AuthorizationPolicy);
        Assert.Equal(GatewayRoutes.Anonymous, routes["sessions-create"].AuthorizationPolicy);
        Assert.Equal(GatewayRoutes.Anonymous, routes["meetings-widget-join"].AuthorizationPolicy);
        Assert.Equal("X-Widget-Key", routes["meetings-widget-join"].Match.Headers!.Single().Name);
        Assert.Equal(GatewayRoutes.MeetingsCluster, routes["hooks-slack-commands"].ClusterId);
        Assert.Equal(GatewayRoutes.Anonymous, routes["hooks-slack-commands"].AuthorizationPolicy);
        Assert.Equal(["POST"], routes["sessions-create"].Match.Methods);
        Assert.True(routes["sessions-create"].Order < routes["api"].Order);
        var clusters = GatewayRoutes.Clusters(new GatewayOptions { StageUrl = "http://s" }).ToDictionary(c => c.ClusterId);
        Assert.Equal("http://s", clusters[GatewayRoutes.WidgetCluster].Destinations!["primary"].Address);
    }

    [Fact]
    public void Forwarding_trusts_only_listed_proxies()
    {
        var options = new ForwardedHeadersOptions();
        GatewaySetup.ConfigureForwarding(options, null);
        Assert.Empty(options.KnownProxies);
        Assert.Empty(options.KnownIPNetworks);
        Assert.Equal(ForwardedHeaders.None, options.ForwardedHeaders);
        GatewaySetup.ConfigureForwarding(options, "none");
        Assert.Equal(ForwardedHeaders.None, options.ForwardedHeaders);
        GatewaySetup.ConfigureForwarding(options, "10.1.0.0/16, 192.0.2.10/32");
        Assert.Equal(2, options.KnownIPNetworks.Count);
        Assert.True(options.ForwardedHeaders.HasFlag(ForwardedHeaders.XForwardedFor));

        var core = new ForwardedHeadersOptions();
        DemoAgent.Core.Api.CoreApiSetup.ConfigureForwarding(core, " ");
        Assert.Equal(6, core.KnownIPNetworks.Count);
    }

    [Fact]
    public void Concurrency_limits_parse_and_default()
    {
        var limits = new ConcurrencyLimits("growth=7, enterprise=40");
        Assert.Equal(7, limits.ForPlan("growth"));
        Assert.Equal(40, limits.ForPlan("enterprise"));
        Assert.Equal(2, limits.ForPlan("starter"));
        Assert.Equal(2, limits.ForPlan("unknown"));
        Assert.Equal(ConcurrencyLimits.DefaultPerVisitor, limits.PerVisitor);
        Assert.Throws<FormatException>(() => new ConcurrencyLimits("growth=lots"));
        Assert.Throws<FormatException>(() => new ConcurrencyLimits("growth=0"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ConcurrencyLimits(null, 0));
    }
}
