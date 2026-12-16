using DemoAgent.Core.Api.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace DemoAgent.UnitTests.Api;

/// <summary>
/// RBAC audit (ADR 0045): every Core.Api endpoint carries the role policy of the table below, derived from 03-api.md
/// section 1 (viewer reads, editor edits drafts / knowledge / links / playbooks, admin configures and publishes, owner
/// everything incl. privacy export). A new endpoint fails this test until it is added to the table, so no route can ship
/// without a deliberate role. The integration test <c>RbacApiTests</c> checks the same table over HTTP.
/// </summary>
public sealed class RbacMatrixTests
{
    public const string Anonymous = "anonymous";

    /// <summary>"METHOD route" -> the policy that must guard it. Worker and knowledge-search use their own schemes.</summary>
    public static readonly IReadOnlyDictionary<string, string> Expected = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Sessions (4.1): the widget/link start is public (key + origin or link token); admins read; admin ends.
        ["POST /v1/sessions"] = Anonymous,
        ["GET /v1/sessions"] = Roles.Viewer,
        ["GET /v1/sessions/live"] = Roles.Viewer,
        ["GET /v1/sessions/live/stream"] = Roles.Viewer,
        ["GET /v1/sessions/{id:guid}"] = Roles.Viewer,
        ["GET /v1/sessions/{id:guid}/events"] = Roles.Viewer,
        ["POST /v1/sessions/{id:guid}/end"] = Roles.Admin,

        // Target apps (4.2): configuration is admin.
        ["GET /v1/apps"] = Roles.Viewer,
        ["GET /v1/apps/{id:guid}"] = Roles.Viewer,
        ["POST /v1/apps"] = Roles.Admin,
        ["PUT /v1/apps/{id:guid}"] = Roles.Admin,
        ["PUT /v1/apps/{id:guid}/credentials"] = Roles.Admin,
        ["POST /v1/apps/{id:guid}/test-login"] = Roles.Admin,
        ["POST /v1/apps/{id:guid}/explore"] = Roles.Admin,
        ["GET /v1/jobs/{id:guid}"] = Roles.Viewer,

        // Product maps: editors edit drafts and import, only admins publish.
        ["GET /v1/apps/{appId:guid}/maps"] = Roles.Viewer,
        ["GET /v1/apps/{appId:guid}/maps/{version:int}"] = Roles.Viewer,
        ["PUT /v1/apps/{appId:guid}/maps/{version:int}"] = Roles.Editor,
        ["POST /v1/apps/{appId:guid}/maps/{version:int}/publish"] = Roles.Admin,
        ["POST /v1/apps/{appId:guid}/maps/import"] = Roles.Editor,
        ["GET /v1/apps/{appId:guid}/maps/{version:int}/export"] = Roles.Viewer,

        // Forbidden rules: "CRUD admin+ only" (editors cannot change them).
        ["GET /v1/apps/{appId:guid}/forbidden-rules"] = Roles.Admin,
        ["GET /v1/apps/{appId:guid}/forbidden-rules/{id:guid}"] = Roles.Admin,
        ["POST /v1/apps/{appId:guid}/forbidden-rules"] = Roles.Admin,
        ["PUT /v1/apps/{appId:guid}/forbidden-rules/{id:guid}"] = Roles.Admin,
        ["DELETE /v1/apps/{appId:guid}/forbidden-rules/{id:guid}"] = Roles.Admin,

        // Playbooks: drafts by editors, publish by admins.
        ["GET /v1/apps/{appId:guid}/playbooks"] = Roles.Viewer,
        ["GET /v1/apps/{appId:guid}/playbooks/{id:guid}"] = Roles.Viewer,
        ["POST /v1/apps/{appId:guid}/playbooks"] = Roles.Editor,
        ["PUT /v1/apps/{appId:guid}/playbooks/{id:guid}"] = Roles.Editor,
        ["DELETE /v1/apps/{appId:guid}/playbooks/{id:guid}"] = Roles.Editor,
        ["POST /v1/apps/{appId:guid}/playbooks/{id:guid}/publish"] = Roles.Admin,
        ["POST /v1/apps/{appId:guid}/playbooks/{id:guid}/test"] = Roles.Editor,

        // Personas (ADR 0020: admins edit personas), knowledge and links (editor+).
        ["GET /v1/personas"] = Roles.Viewer,
        ["GET /v1/personas/{id:guid}"] = Roles.Viewer,
        ["POST /v1/personas"] = Roles.Admin,
        ["PUT /v1/personas/{id:guid}"] = Roles.Admin,
        ["DELETE /v1/personas/{id:guid}"] = Roles.Admin,
        ["POST /v1/personas/{id:guid}/preview-voice"] = Roles.Editor,
        ["GET /v1/knowledge-sources"] = Roles.Viewer,
        ["GET /v1/knowledge-sources/{id:guid}"] = Roles.Viewer,
        ["POST /v1/knowledge-sources"] = Roles.Editor,
        ["PUT /v1/knowledge-sources/{id:guid}"] = Roles.Editor,
        ["DELETE /v1/knowledge-sources/{id:guid}"] = Roles.Editor,
        ["POST /v1/knowledge-sources/{id:guid}/ingest"] = Roles.Editor,
        ["POST /v1/knowledge/upload"] = Roles.Editor,
        ["POST /v1/knowledge/search"] = KnowledgeSearchAuth.Policy,
        ["POST /v1/links"] = Roles.Editor,
        ["POST /v1/links/bulk"] = Roles.Editor,

        // Privacy (4.6): deletion by admins, export owner only.
        ["POST /v1/privacy/delete-visitor"] = Roles.Admin,
        ["GET /v1/privacy/export-visitor"] = Roles.Owner,
        ["POST /v1/privacy/export-visitor"] = Roles.Owner,
    };

    private static List<(string Key, RouteEndpoint Endpoint)> Endpoints(WebApplicationFactory<Program> factory)
    {
        var source = factory.Services.GetRequiredService<EndpointDataSource>();
        return [.. source.Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"]).Select(m => (Key: $"{m} {Route(e)}", Endpoint: e)))];
    }

    /// <summary>The route template; group-mapped "" routes end in a slash, which the table leaves out.</summary>
    public static string Route(RouteEndpoint endpoint) =>
        endpoint.RoutePattern.RawText is { Length: > 1 } raw ? raw.TrimEnd('/') : endpoint.RoutePattern.RawText ?? string.Empty;

    private static string PolicyOf(Endpoint endpoint)
    {
        if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            return Anonymous;
        }

        var policies = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy ?? "(default)").Distinct().ToList();
        return policies.Count == 0 ? "(none)" : string.Join("+", policies);
    }

    private static WebApplicationFactory<Program> Factory() => new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
    {
        web.UseSetting("DEPLOYMENT_ENVIRONMENT", "test");
        web.UseSetting("POSTGRES_CONNECTION", "Host=localhost;Database=unused;Username=unused;Password=unused");
        web.UseSetting("OIDC_AUDIENCE", "demoagent-api");
    });

    [Fact]
    public async Task Every_v1_endpoint_enforces_the_role_table()
    {
        await using var factory = Factory();
        var actual = Endpoints(factory).Where(e => e.Key.Contains(" /v1/", StringComparison.Ordinal)
            && !e.Key.EndsWith("/v1/openapi.json", StringComparison.Ordinal)).ToList();
        var problems = new List<string>();
        foreach (var (key, endpoint) in actual)
        {
            var policy = PolicyOf(endpoint);
            if (!Expected.TryGetValue(key, out var expected))
            {
                problems.Add($"{key}: not in the RBAC table (has {policy})");
            }
            else if (policy != expected)
            {
                problems.Add($"{key}: expected {expected}, has {policy}");
            }
        }

        problems.AddRange(Expected.Keys.Except(actual.Select(a => a.Key)).Select(k => $"{k}: in the table but not mapped"));
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public async Task Only_health_openapi_and_session_start_are_public()
    {
        await using var factory = Factory();
        var open = Endpoints(factory).Where(e => PolicyOf(e.Endpoint) is Anonymous or "(none)").Select(e => e.Key).Order().ToList();
        Assert.All(open, key => Assert.True(
            key == "POST /v1/sessions" || key.Contains("/health/", StringComparison.Ordinal)
            || key.EndsWith("/v1/openapi.json", StringComparison.Ordinal), $"{key} has no authorization"));
    }

    [Fact]
    public async Task Worker_endpoints_need_the_worker_scheme()
    {
        await using var factory = Factory();
        var worker = Endpoints(factory).Where(e => e.Key.Contains("/internal/", StringComparison.Ordinal)
            || e.Key.Contains("worker", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(worker);
        Assert.All(worker, e => Assert.Equal(WorkerAuth.Policy, PolicyOf(e.Endpoint)));
    }

    [Fact]
    public void Role_policies_admit_higher_roles_only()
    {
        Assert.Equal([Roles.Viewer, Roles.Editor, Roles.Admin, Roles.Owner], Roles.AtLeast(Roles.Viewer));
        Assert.Equal([Roles.Admin, Roles.Owner], Roles.AtLeast(Roles.Admin));
        Assert.Equal([Roles.Owner], Roles.AtLeast(Roles.Owner));
        Assert.Throws<ArgumentOutOfRangeException>(() => Roles.AtLeast("ops"));
    }
}
