extern alias orchestrator;

using orchestrator::DemoAgent.Orchestrator.Assignment;

namespace DemoAgent.UnitTests.Orchestrator;

/// <summary>Review M1: same host-wildcard rule as infra/egress-proxy/egress_allowlist.py.</summary>
public sealed class AllowlistHostRuleTests
{
    [Theory]
    [InlineData("https://app.acme.com/**")]
    [InlineData("https://*.acme.com/**")]
    [InlineData("*://*.acme.com/**")]
    [InlineData("https://*.acme.co.uk/**")]
    [InlineData("https://*.acme.de/**")]
    [InlineData("http://fixture-app:4000/**")]
    [InlineData("fixture-app")]
    [InlineData("http://10.0.0.5:4000/**")]
    [InlineData("http://[::1]:4000/**")]
    [InlineData("https://bücher.example/**")]
    [InlineData("https://*.bücher.example/**")]
    [InlineData("https://App.Acme.com./**")]
    public void Narrow_globs_are_allowed(string glob) => Assert.True(AllowlistHostRule.IsAllowed(glob));

    [Theory]
    [InlineData("*")]
    [InlineData("**")]
    [InlineData("*.*")]
    [InlineData("https://*/**")]
    [InlineData("https://*.com/**")]
    [InlineData("https://*.io/**")]
    [InlineData("https://*.co.uk/**")]
    [InlineData("https://*.com.au/**")]
    [InlineData("https://*.co.de/**")]
    [InlineData("https://a*/**")]
    [InlineData("https://a*.acme.com/**")]
    [InlineData("https://*-x.acme.com/**")]
    [InlineData("https://a.*.acme.com/**")]
    [InlineData("https://**.acme.com/**")]
    [InlineData("https://*.acme.*/**")]
    [InlineData("https://*..acme.com/**")]
    [InlineData("http://10.0.0.*:4000/**")]
    [InlineData("https://*5/**")]
    [InlineData("https://bü*.example/**")]
    [InlineData("https://[a-z]cme.com/**")]
    [InlineData("/only/a/path")]
    public void Broad_or_invalid_globs_are_rejected(string glob) => Assert.False(AllowlistHostRule.IsAllowed(glob));
}
