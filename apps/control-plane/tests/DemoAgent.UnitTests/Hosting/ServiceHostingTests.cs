using System.Net;
using DemoAgent.Shared.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace DemoAgent.UnitTests.Hosting;

public sealed class ServiceHostingTests
{
    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task HealthEndpoint_ReturnsOk_WhenHealthy(string path)
    {
        await using var app = await StartAsync(failingReadyCheck: false);

        using var response = await app.GetTestClient().GetAsync(new Uri(path, UriKind.Relative), CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Ready_Returns503_WhileLiveStaysOk_WhenAReadyCheckFails()
    {
        await using var app = await StartAsync(failingReadyCheck: true);
        var client = app.GetTestClient();
        var ct = CancellationToken.None;

        using var ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), ct);
        using var live = await client.GetAsync(new Uri("/health/live", UriKind.Relative), ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
    }

    private static async Task<WebApplication> StartAsync(bool failingReadyCheck)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var health = builder.Services.AddDemoAgentHealth();
        if (failingReadyCheck)
        {
            health.AddCheck("db", () => HealthCheckResult.Unhealthy(), tags: [ServiceHosting.ReadyTag]);
        }

        var app = builder.Build();
        app.MapDemoAgentHealth();
        await app.StartAsync();
        return app;
    }
}
