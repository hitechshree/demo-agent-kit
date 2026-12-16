using System.Net;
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
    };

    private static HttpRequestMessage Request(string route)
    {
        var parts = route.Split(' ', 2);
        var path = IdPattern().Replace(parts[1], _ => Guid.CreateVersion7().ToString());
        var request = new HttpRequestMessage(new HttpMethod(parts[0]), path);
        if (parts[0] is "POST" or "PUT")
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        return request;
    }

    private async Task<HttpStatusCode> StatusAs(string role, string route)
    {
        using var request = Request(route);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var response = await api.Client(role).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        return response.StatusCode;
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
