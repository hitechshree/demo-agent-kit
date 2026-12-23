extern alias gateway;

using System.Net;
using DemoAgent.Shared.Security;
using gateway::DemoAgent.Gateway;
using gateway::DemoAgent.Gateway.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace DemoAgent.UnitTests.Api;

/// <summary>ADR 0046: per-address webhook buckets first; the provider's shared bucket only for signed-looking calls.</summary>
public sealed class GatewayWebhookLimitTests
{
    private const string Signature = "v1,K5oZfzN95Z9UVu1EsfQmfVNQhnkZ2pj9o9NDN/H/pI4=";

    private static readonly IServiceProvider Services =
        new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider();

    private static DefaultHttpContext Hook(string address, string provider = "meeting-provider", bool withSignature = false,
        string prefix = "webhook-")
    {
        var http = new DefaultHttpContext { RequestServices = Services };
        http.Request.Method = "POST";
        http.Request.Path = "/v1/hooks/" + provider;
        http.Connection.RemoteIpAddress = IPAddress.Parse(address);
        http.Response.Body = new MemoryStream();
        if (withSignature)
        {
            http.Request.Headers[prefix + "id"] = "msg_2KWPBgLlAfxdpx2AI54pPJ85f4W";
            http.Request.Headers[prefix + "timestamp"] = "1765800000";
            http.Request.Headers[prefix + "signature"] = Signature;
        }

        return http;
    }

    private static (RateLimitMiddleware Middleware, Func<int> Passed) Middleware(GatewayOptions options)
    {
        var passed = 0;
        var gate = new RateLimitGate(new InMemorySlidingWindowLimiter(TimeProvider.System), TimeProvider.System,
            NullLogger<RateLimitGate>.Instance);
        var middleware = new RateLimitMiddleware(_ =>
        {
            passed++;
            return Task.CompletedTask;
        }, gate, MsOptions.Create(options), new IpHasher("k"), RateLimitMiddleware.Stage.Route);
        return (middleware, () => passed);
    }

    [Fact]
    public void Webhooks_get_a_per_address_bucket_then_the_provider_bucket()
    {
        var hasher = new IpHasher("k");
        var options = new GatewayOptions();
        var policies = RateLimitMiddleware.SelectAll(Hook("2001:db8:1:2::1", withSignature: true), options, hasher);
        Assert.Equal(["webhooks-client", "webhooks"], policies.Select(p => p.Name));
        Assert.Equal((50, "hooks:meeting-provider"), (policies[0].Limit, policies[1].Key));
        Assert.StartsWith("hooks:meeting-provider:client:", policies[0].Key, StringComparison.Ordinal);
        Assert.DoesNotContain("2001", policies[0].Key, StringComparison.Ordinal);

        // IPv6 is grouped by /64, so rotating the interface id does not give a fresh bucket.
        var other = RateLimitMiddleware.SelectAll(Hook("2001:db8:1:2:ffff::9", withSignature: true), options, hasher);
        Assert.Equal(policies[0].Key, other[0].Key);
        var elsewhere = RateLimitMiddleware.SelectAll(Hook("2001:db8:1:3::1", withSignature: true), options, hasher);
        Assert.NotEqual(policies[0].Key, elsewhere[0].Key);
    }

    [Theory]
    [InlineData("meeting-provider", true, "webhooks")]
    [InlineData("meeting-provider", false, "webhooks-unsigned")]
    [InlineData("salesforce", false, "webhooks")]
    [InlineData("microsoft", false, "webhooks")]
    [InlineData("unknown-name", false, "webhooks")]
    public void Shared_bucket_depends_on_the_signature_headers(string provider, bool withSignature, string expected)
    {
        var policies = RateLimitMiddleware.SelectAll(Hook("198.51.100.7", provider, withSignature), new GatewayOptions(), new IpHasher("k"));
        Assert.Equal(expected, policies[^1].Name);
    }

    [Fact]
    public void Signature_headers_are_checked_for_presence_and_format_per_provider()
    {
        static WebhookSignatureHeaders.Kind Classify(string provider, params (string Name, string Value)[] headers)
        {
            var dictionary = new HeaderDictionary();
            foreach (var (name, value) in headers)
            {
                dictionary[name] = value;
            }

            return WebhookSignatureHeaders.Classify(provider, dictionary);
        }

        var signed = WebhookSignatureHeaders.Kind.WithSignature;
        var unsigned = WebhookSignatureHeaders.Kind.WithoutSignature;
        Assert.Equal(signed, Classify("meeting-provider", ("svix-id", "msg_1"), ("svix-timestamp", "1765800000"), ("svix-signature", Signature)));
        Assert.Equal(signed, Classify("meeting-provider", ("webhook-id", "msg_1"), ("webhook-timestamp", "1765800000"),
            ("webhook-signature", Signature + " " + Signature)));
        Assert.Equal(unsigned, Classify("meeting-provider", ("webhook-id", "msg_1"), ("webhook-timestamp", "now"), ("webhook-signature", Signature)));
        Assert.Equal(unsigned, Classify("meeting-provider", ("webhook-id", "msg_1"), ("webhook-timestamp", "1"), ("webhook-signature", "v1,short")));
        Assert.Equal(unsigned, Classify("meeting-provider"));

        var hex = new string('a', 64);
        Assert.Equal(signed, Classify("slack", ("X-Slack-Signature", "v0=" + hex), ("X-Slack-Request-Timestamp", "1765800000")));
        Assert.Equal(unsigned, Classify("slack", ("X-Slack-Signature", hex), ("X-Slack-Request-Timestamp", "1765800000")));
        Assert.Equal(signed, Classify("hubspot", ("X-HubSpot-Signature-v3", "K5oZfzN95Z9UVu1EsfQmfVNQhnkZ2pj9o9NDN/H/pI4="),
            ("X-HubSpot-Request-Timestamp", "1765800000000")));
        Assert.Equal(signed, Classify("hubspot", ("X-HubSpot-Signature", hex)));
        Assert.Equal(unsigned, Classify("hubspot", ("X-HubSpot-Signature-v3", "x")));
        Assert.Equal(signed, Classify("google", ("X-Goog-Channel-ID", "chan-1"), ("X-Goog-Channel-Token", "tok_1")));
        Assert.Equal(unsigned, Classify("google", ("X-Goog-Channel-ID", "chan-1")));
        Assert.Equal(WebhookSignatureHeaders.Kind.NoScheme, Classify("salesforce"));
        Assert.Equal(WebhookSignatureHeaders.Kind.NoScheme, Classify("other"));
    }

    [Fact]
    public async Task An_unsigned_flood_does_not_starve_the_real_provider()
    {
        var (middleware, passed) = Middleware(new GatewayOptions { WebhookRateLimitPerSecond = 3, WebhookUnsignedRateLimitPerSecond = 2 });

        // Many attacker addresses without signatures: only the small unsigned bucket is used up.
        var refused = 0;
        for (var i = 1; i <= 20; i++)
        {
            var http = Hook("203.0.113." + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await middleware.InvokeAsync(http);
            refused += http.Response.StatusCode == 429 ? 1 : 0;
        }

        Assert.Equal((2, 18), (passed(), refused));

        // The provider's signed deliveries still have their whole budget.
        for (var i = 0; i < 3; i++)
        {
            var signed = Hook("198.51.100.7", withSignature: true);
            await middleware.InvokeAsync(signed);
            Assert.Equal(200, signed.Response.StatusCode);
        }

        Assert.Equal(5, passed());
    }

    [Fact]
    public async Task One_address_cannot_use_more_than_its_own_bucket()
    {
        var (middleware, passed) = Middleware(new GatewayOptions { WebhookClientRateLimitPerSecond = 2 });
        var last = Hook("198.51.100.9", withSignature: true);
        for (var i = 0; i < 5; i++)
        {
            last = Hook("198.51.100.9", withSignature: true);
            await middleware.InvokeAsync(last);
        }

        Assert.Equal(429, last.Response.StatusCode);
        Assert.Equal(2, passed());

        var provider = Hook("198.51.100.7", withSignature: true);
        await middleware.InvokeAsync(provider);
        Assert.Equal(200, provider.Response.StatusCode);
    }

    [Fact]
    public async Task Requests_outside_the_limited_routes_pass_through()
    {
        var (middleware, passed) = Middleware(new GatewayOptions());
        var http = new DefaultHttpContext { RequestServices = Services };
        http.Request.Method = "GET";
        http.Request.Path = "/stage/index.html";
        await middleware.InvokeAsync(http);
        Assert.Equal(1, passed());
    }
}
