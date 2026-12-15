using System.Net;
using System.Net.Http.Headers;
using DemoAgent.Core.Api.Seed;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Authentication and problem-details behaviour shared by every endpoint (03-api.md sections 1 and 3).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AuthApiTests(ApiFixture api)
{
    private static readonly Uri Personas = new("/v1/personas", UriKind.Relative);

    [Fact]
    public async Task Missing_token_is_unauthorized_problem()
    {
        await ApiAssert.Problem(await api.Anonymous().GetAsync(Personas), HttpStatusCode.Unauthorized, "unauthorized");
    }

    [Theory]
    [InlineData("wrong-audience")]
    [InlineData("expired")]
    [InlineData("no-tenant")]
    [InlineData("garbage")]
    public async Task Invalid_tokens_are_rejected(string kind)
    {
        var token = kind switch
        {
            "wrong-audience" => ApiFixture.Token(R.Owner, api.TenantA, audience: "other-api"),
            "expired" => ApiFixture.Token(R.Owner, api.TenantA, expires: DateTime.UtcNow.AddMinutes(-10)),
            "no-tenant" => ApiFixture.Token(R.Owner, api.TenantA, includeTenant: false),
            _ => "not.a.jwt",
        };
        var client = api.Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        await ApiAssert.Problem(await client.GetAsync(Personas), HttpStatusCode.Unauthorized, "unauthorized");
    }

    [Fact]
    public async Task Unknown_role_is_forbidden()
    {
        await ApiAssert.Forbidden(await api.Client("guest").GetAsync(Personas));
    }

    [Fact]
    public async Task Tenant_comes_from_the_token_not_the_query()
    {
        var client = api.Client(R.Viewer, api.TenantB);
        var list = await ApiAssert.Ok(await client.GetAsync(new Uri($"/v1/personas?tenant_id={api.TenantA}", UriKind.Relative)));
        Assert.All(list.EnumerateArray(), p => Assert.NotEqual(DevSeeder.AvaPersonaId, p.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task Unknown_route_is_not_found_problem()
    {
        await ApiAssert.NotFound(await api.Client(R.Viewer).GetAsync(new Uri("/v1/nope", UriKind.Relative)));
    }

    [Fact]
    public async Task Health_endpoints_need_no_token()
    {
        Assert.Equal(HttpStatusCode.OK, (await api.Anonymous().GetAsync(new Uri("/health/live", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Anonymous().GetAsync(new Uri("/health/ready", UriKind.Relative))).StatusCode);
    }
}
