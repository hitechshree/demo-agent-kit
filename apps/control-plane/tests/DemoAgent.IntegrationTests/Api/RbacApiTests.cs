using System.Net;
using System.Security.Claims;
using DemoAgent.Core.Api.Auth;
using System.Text;
using System.Text.RegularExpressions;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>
/// RBAC audit over HTTP (ADR 0045): for every role-guarded endpoint of the table in 03-api.md (kept in
/// <see cref="Table"/>, mirrored by the unit test RbacMatrixTests that also fails on unlisted routes), each lower role gets
/// 403 and the lowest allowed role gets past authorization. Ids are random, bodies empty: allowed calls end in 400/404,
/// so nothing is changed.
/// </summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed partial class RbacApiTests(ApiFixture api)
{
    private static readonly string[] Ladder = [R.Viewer, R.Editor, R.Admin, R.Owner];

    public static readonly TheoryData<string, string> Table = new()
    {
        { "GET /v1/sessions", R.Viewer }, { "GET /v1/sessions/live", R.Viewer }, { "GET /v1/sessions/live/stream", R.Viewer },
        { "GET /v1/sessions/{id}", R.Viewer }, { "GET /v1/sessions/{id}/events", R.Viewer }, { "POST /v1/sessions/{id}/end", R.Admin },
        { "GET /v1/apps", R.Viewer }, { "GET /v1/apps/{id}", R.Viewer }, { "POST /v1/apps", R.Admin }, { "PUT /v1/apps/{id}", R.Admin },
        { "PUT /v1/apps/{id}/credentials", R.Admin }, { "POST /v1/apps/{id}/test-login", R.Admin },
        { "POST /v1/apps/{id}/explore", R.Admin }, { "GET /v1/jobs/{id}", R.Viewer },
        { "GET /v1/apps/{id}/maps", R.Viewer }, { "GET /v1/apps/{id}/maps/999", R.Viewer }, { "PUT /v1/apps/{id}/maps/999", R.Editor },
        { "POST /v1/apps/{id}/maps/999/publish", R.Admin }, { "POST /v1/apps/{id}/maps/import", R.Editor },
        { "GET /v1/apps/{id}/maps/999/export", R.Viewer },
        { "GET /v1/apps/{id}/forbidden-rules", R.Admin }, { "GET /v1/apps/{id}/forbidden-rules/{id}", R.Admin },
        { "POST /v1/apps/{id}/forbidden-rules", R.Admin }, { "PUT /v1/apps/{id}/forbidden-rules/{id}", R.Admin },
        { "DELETE /v1/apps/{id}/forbidden-rules/{id}", R.Admin },
        { "GET /v1/apps/{id}/playbooks", R.Viewer }, { "GET /v1/apps/{id}/playbooks/{id}", R.Viewer },
        { "POST /v1/apps/{id}/playbooks", R.Editor }, { "PUT /v1/apps/{id}/playbooks/{id}", R.Editor },
        { "DELETE /v1/apps/{id}/playbooks/{id}", R.Editor }, { "POST /v1/apps/{id}/playbooks/{id}/publish", R.Admin },
        { "POST /v1/apps/{id}/playbooks/{id}/test", R.Editor },
        { "GET /v1/personas", R.Viewer }, { "GET /v1/personas/{id}", R.Viewer }, { "POST /v1/personas", R.Admin },
        { "PUT /v1/personas/{id}", R.Admin }, { "DELETE /v1/personas/{id}", R.Admin }, { "POST /v1/personas/{id}/preview-voice", R.Editor },
        { "GET /v1/knowledge-sources", R.Viewer }, { "GET /v1/knowledge-sources/{id}", R.Viewer },
        { "POST /v1/knowledge-sources", R.Editor }, { "PUT /v1/knowledge-sources/{id}", R.Editor },
        { "DELETE /v1/knowledge-sources/{id}", R.Editor }, { "POST /v1/knowledge-sources/{id}/ingest", R.Editor },
        { "POST /v1/knowledge/upload", R.Editor }, { "POST /v1/links", R.Editor }, { "POST /v1/links/bulk", R.Editor },
        { "POST /v1/privacy/delete-visitor", R.Admin }, { "GET /v1/privacy/export-visitor", R.Owner },
        { "POST /v1/privacy/export-visitor", R.Owner },
        // Added with main's tenant admin API (ADR 0041), decks (0032), integrations and webhooks (0026), editors (0033).
        { "PUT /v1/apps/{id}/credentials/totp", R.Admin }, { "GET /v1/apps/{id}/onboarding", R.Viewer }, { "GET /v1/links", R.Editor },
        { "GET /v1/decks", R.Viewer }, { "GET /v1/decks/{id}", R.Viewer }, { "POST /v1/decks", R.Editor },
        { "POST /v1/decks/{id}/render", R.Editor }, { "DELETE /v1/decks/{id}", R.Editor },
        { "GET /v1/integrations", R.Viewer }, { "POST /v1/integrations/unknown-crm/install", R.Admin },
        { "PUT /v1/integrations/freshsales", R.Admin }, { "DELETE /v1/integrations/{id}", R.Admin },
        { "GET /v1/integrations/deliveries", R.Viewer }, { "GET /v1/integrations/deliveries/{id}", R.Admin },
        { "POST /v1/integrations/deliveries/{id}/retry", R.Admin },
        { "GET /v1/webhooks", R.Admin }, { "POST /v1/webhooks", R.Admin }, { "PUT /v1/webhooks/{id}", R.Admin },
        { "DELETE /v1/webhooks/{id}", R.Admin }, { "POST /v1/webhooks/{id}/rotate-secret", R.Admin },
        { "GET /v1/leads", R.Viewer }, { "GET /v1/audit-log", R.Admin }, { "GET /v1/settings/tenant", R.Admin },
        { "PUT /v1/settings/tenant", R.Admin }, { "GET /v1/usage/current", R.Viewer }, { "GET /v1/usage/export", R.Admin },
        { "PUT /v1/usage/settings", R.Owner }, { "GET /v1/users", R.Admin }, { "GET /v1/users/me", R.Viewer },
        { "POST /v1/users/invitations", R.Owner }, { "PUT /v1/users/{id}/role", R.Owner }, { "DELETE /v1/users/{id}", R.Owner },
    };

    /// <summary>Ops routes (ADR 0041) need the separate ops_role claim: even a tenant owner without it gets 403.</summary>
    public static readonly TheoryData<string> OpsRoutes = new()
    {
        "POST /v1/ops/tenants", "GET /v1/ops/tenants/{id}", "PUT /v1/ops/tenants/{id}/plan",
        "POST /v1/ops/tenants/{id}/suspend", "POST /v1/ops/tenants/{id}/reactivate",
    };

    private static readonly HashSet<string> FormRoutes =
        new(["POST /v1/decks", "POST /v1/knowledge/upload", "POST /v1/links/bulk"], StringComparer.Ordinal);

    private static HttpRequestMessage Request(string route)
    {
        var parts = route.Split(' ', 2);
        var path = IdPattern().Replace(parts[1], _ => Guid.CreateVersion7().ToString());
        var request = new HttpRequestMessage(new HttpMethod(parts[0]), path);
        if (FormRoutes.Contains(route))
        {
            // File uploads accept only multipart forms; an empty form reaches authorization and then fails validation.
            request.Content = new MultipartFormDataContent { { new StringContent(""), "unused" } };
        }
        else if (parts[0] is "POST" or "PUT")
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        return request;
    }

    private Task<HttpStatusCode> StatusAs(string role, string route) => StatusWith(api.Client(role), route);

    private static async Task<HttpStatusCode> StatusWith(HttpClient client, string route)
    {
        using var request = Request(route);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        return response.StatusCode;
    }

    [Theory]
    [MemberData(nameof(OpsRoutes))]
    public async Task Ops_routes_refuse_every_tenant_role_and_admit_the_ops_claim(string route)
    {
        foreach (var role in Ladder)
        {
            Assert.True(await StatusAs(role, route) == HttpStatusCode.Forbidden, $"{route} as {role} should be 403");
        }

        var ops = api.ClientWith(R.Viewer, api.TenantA, "rbac-ops-1", new Claim(OpsAuth.Claim, OpsAuth.Value));
        var allowed = await StatusWith(ops, route);
        Assert.True(allowed is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.InternalServerError),
            $"{route} as ops got {(int)allowed}");
    }

    [Theory]
    [MemberData(nameof(Table))]
    public async Task Lower_roles_are_forbidden_and_the_minimum_role_is_admitted(string route, string minimum)
    {
        var index = Array.IndexOf(Ladder, minimum);
        foreach (var lower in Ladder[..index])
        {
            Assert.True(await StatusAs(lower, route) == HttpStatusCode.Forbidden, $"{route} as {lower} should be 403");
        }

        var allowed = await StatusAs(minimum, route);
        Assert.True(allowed is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.InternalServerError),
            $"{route} as {minimum} got {(int)allowed}");
    }

    [GeneratedRegex(@"\{id\}")]
    private static partial Regex IdPattern();
}
