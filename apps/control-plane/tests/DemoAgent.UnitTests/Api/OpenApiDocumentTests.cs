using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DemoAgent.UnitTests.Api;

/// <summary>
/// The committed OpenAPI document (packages/contracts/schemas/api/openapi.json) must match what Core.Api serves.
/// Regenerate with <c>make openapi</c> (UPDATE_OPENAPI=1). CI runs this test, so drift fails the build.
/// </summary>
public sealed class OpenApiDocumentTests
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    [Fact]
    public async Task Committed_openapi_matches_the_served_document()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseSetting("DEPLOYMENT_ENVIRONMENT", "test");
            web.UseSetting("POSTGRES_CONNECTION", "Host=localhost;Database=unused;Username=unused;Password=unused");
            web.UseSetting("OIDC_AUDIENCE", "demoagent-api");
        });
        var served = await factory.CreateClient().GetStringAsync(new Uri("/v1/openapi.json", UriKind.Relative));
        var normalized = JsonSerializer.Serialize(JsonDocument.Parse(served).RootElement, Indented).ReplaceLineEndings("\n") + "\n";
        var path = CommittedPath();
        if (Environment.GetEnvironmentVariable("UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, normalized);
        }

        Assert.True(File.Exists(path), "Missing committed OpenAPI document; run make openapi.");
        var committed = (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n");
        Assert.True(committed == normalized, "OpenAPI drift: run make openapi and commit packages/contracts/schemas/api/openapi.json.");
    }

    [Fact]
    public async Task Document_covers_every_endpoint_group()
    {
        var document = JsonDocument.Parse(await File.ReadAllTextAsync(CommittedPath())).RootElement;
        var paths = document.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        foreach (var expected in new[]
                 {
                     "/v1/sessions", "/v1/sessions/{id}/end", "/v1/apps", "/v1/apps/{id}/credentials",
                     "/v1/apps/{appId}/maps/{version}", "/v1/apps/{appId}/forbidden-rules", "/v1/apps/{appId}/playbooks/{id}/publish",
                     "/v1/personas", "/v1/knowledge-sources", "/v1/knowledge/upload", "/v1/links", "/v1/links/bulk",
                     "/v1/privacy/delete-visitor", "/v1/privacy/export-visitor", "/v1/apps/{id}/onboarding", "/v1/audit-log", "/v1/leads", "/v1/settings/tenant",
                 })
        {
            Assert.Contains(expected, paths);
        }

        Assert.DoesNotContain(paths, p => p.Contains("tenant_id", StringComparison.Ordinal));
    }

    private static string CommittedPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "packages", "contracts")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("Repository root not found."),
            "packages", "contracts", "schemas", "api", "openapi.json");
    }
}
