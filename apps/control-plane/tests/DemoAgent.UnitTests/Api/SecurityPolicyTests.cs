using DemoAgent.Shared.Security;
using System.Net;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Endpoints;

namespace DemoAgent.UnitTests.Api;

public sealed class SecurityPolicyTests
{
    private static readonly UrlPolicy Production = new(allowPrivate: false);
    private static readonly UrlPolicy Development = new(allowPrivate: true);

    [Theory]
    [InlineData("https://app.acme.com/login", true)]
    [InlineData("https://1.1.1.1/", true)]
    [InlineData("https://203.0.113.10/", false)] // documentation range (ADR 0017)
    [InlineData("http://app.acme.com/", false)]
    [InlineData("https://localhost/", false)]
    [InlineData("https://127.0.0.1/", false)]
    [InlineData("https://169.254.169.254/latest/meta-data/", false)]
    [InlineData("https://10.0.0.5/", false)]
    [InlineData("https://172.20.1.1/", false)]
    [InlineData("https://192.168.1.1/", false)]
    [InlineData("https://100.64.0.1/", false)]
    [InlineData("https://[::1]/", false)]
    [InlineData("https://[fd00::1]/", false)]
    [InlineData("https://[::ffff:10.0.0.1]/", false)]
    [InlineData("https://postgres/", false)]
    [InlineData("https://metadata.google.internal/", false)]
    [InlineData("https://user:pw@app.acme.com/", false)]
    [InlineData("ftp://app.acme.com/", false)]
    [InlineData("not a url", false)]
    public void Production_allows_only_public_https_hosts(string url, bool allowed) => Assert.Equal(allowed, Production.IsAllowed(url));

    [Theory]
    [InlineData("http://localhost:4000/")]
    [InlineData("http://fixture-app:4000/")]
    public void Development_allows_local_http_targets(string url) => Assert.True(Development.IsAllowed(url));

    [Theory]
    [InlineData("https://app.acme.com/**", true)]
    [InlineData("https://*.acme.com/**", true)]
    [InlineData("https://*", false)]
    [InlineData("https://*.*/**", false)]
    [InlineData("https://ac*me.com/", false)]
    [InlineData("https://*.internal/**", false)]
    [InlineData("acme.com/**", false)]
    [InlineData("", false)]
    public void Allowlist_globs_need_a_concrete_host(string glob, bool allowed) => Assert.Equal(allowed, Production.IsAllowedGlob(glob));

    [Fact]
    public void Ip_hash_is_keyed_and_absent_without_a_key()
    {
        var ip = IPAddress.Parse("198.51.100.7");
        var a = new IpHasher("key-a").Hash(ip);
        Assert.NotNull(a);
        Assert.Equal(32, a.Length);
        Assert.Equal(a, new IpHasher("key-a").Hash(ip));
        Assert.NotEqual(a, new IpHasher("key-b").Hash(ip));
        Assert.Null(new IpHasher(null).Hash(ip));
        Assert.Null(new IpHasher("key-a").Hash(null));
    }

    [Theory]
    [InlineData("\"abc\"", true)]
    [InlineData("W/\"abc\"", true)]
    [InlineData("\"x\", \"abc\"", true)]
    [InlineData("*", true)]
    [InlineData("\"abd\"", false)]
    [InlineData("abc", false)]
    public void If_match_follows_rfc_9110(string header, bool matches) => Assert.Equal(matches, MapEndpoints.ETagMatches(header, "\"abc\""));
}
