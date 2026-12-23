using System.Security.Claims;
using DemoAgent.Core.Api.Users;
using Microsoft.Extensions.Configuration;

namespace DemoAgent.UnitTests.Users;

public sealed class InvitationBindingTests
{
    private static ClaimsPrincipal Principal(string? verified) =>
        new(new ClaimsIdentity(verified is null ? [] : [new Claim("email_verified", verified)], "test"));

    private static IConfiguration Config(string? value) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AUTH_REQUIRE_EMAIL_VERIFIED"] = value }).Build();

    [Theory]
    [InlineData("true", true, true)]
    [InlineData("True", true, true)]
    [InlineData("false", true, false)]
    [InlineData("false", false, false)]
    [InlineData("yes", false, false)]
    [InlineData(null, true, false)]
    [InlineData(null, false, true)]
    public void May_bind_only_with_a_verified_email_or_a_missing_claim_when_not_strict(string? claim, bool strict, bool expected) =>
        Assert.Equal(expected, InvitationBinding.MayBind(Principal(claim), strict));

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("junk", true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("FALSE", false)]
    public void Requirement_defaults_to_strict(string? value, bool expected) =>
        Assert.Equal(expected, InvitationBinding.RequireEmailVerified(Config(value)));
}
