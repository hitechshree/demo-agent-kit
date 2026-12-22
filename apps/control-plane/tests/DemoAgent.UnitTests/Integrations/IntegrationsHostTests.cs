extern alias integrations;

using System.Net;
using integrations::DemoAgent.Integrations;
using integrations::DemoAgent.Integrations.Crm;
using integrations::DemoAgent.Integrations.Data;
using integrations::DemoAgent.Integrations.OAuth;
using integrations::DemoAgent.Integrations.Webhooks;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Hosting;
using DemoAgent.Shared.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DemoAgent.UnitTests.Integrations;

/// <summary>Service wiring of Integrations, the OAuth callback route and the readiness check (no database, no vendor).</summary>
public sealed class IntegrationsHostTests : IDisposable
{
    // Nothing listens on port 1: the readiness check must report PostgreSQL as unreachable.
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x;Timeout=2";
    private readonly string _vault = Path.Combine(Path.GetTempPath(), $"integrations-vault-{Guid.NewGuid():N}.json");

    public IntegrationsHostTests() => File.WriteAllText(_vault, "{}");

    public void Dispose() => File.Delete(_vault);

    [Fact]
    public async Task Callback_redirects_to_the_fixed_console_page_without_echoing_input()
    {
        await using var app = await StartAsync();
        var client = app.GetTestClient();

        using var unknownState = await client.GetAsync(new Uri("/v1/hooks/oauth/hubspot/callback?code=c&state=s", UriKind.Relative));
        using var unknownType = await client.GetAsync(new Uri("/v1/hooks/oauth/evil/callback?code=c&state=s", UriKind.Relative));

        Assert.Equal(HttpStatusCode.Redirect, unknownState.StatusCode);
        Assert.Equal("https://console.demo.test/settings/integrations?integration=hubspot&result=expired",
            unknownState.Headers.Location!.ToString());
        Assert.Equal("no-referrer", unknownState.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("https://console.demo.test/settings/integrations?integration=unknown&result=expired",
            unknownType.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Ready_fails_when_postgres_is_unreachable()
    {
        await using var app = await StartAsync();

        using var ready = await app.GetTestClient().GetAsync(new Uri("/health/ready", UriKind.Relative));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
    }

    [Fact]
    public void Fake_mode_wires_in_memory_connectors_and_webhooks()
    {
        using var provider = Build("fake").BuildServiceProvider();

        Assert.All(provider.GetServices<ICrmConnector>(), c => Assert.IsType<FakeCrmConnector>(c));
        Assert.Equal(4, provider.GetServices<ICrmConnector>().Count());
        Assert.IsType<FakeOAuthTokenClient>(provider.GetRequiredService<IOAuthTokenClient>());
        Assert.NotNull(provider.GetRequiredService<WebhookSender>());
        Assert.NotNull(provider.GetRequiredService<OAuthInstallService>());
        Assert.False(provider.GetRequiredService<WebhookTargetGuard>().AllowPrivate);
    }

    [Fact]
    public void Live_mode_wires_vendor_http_adapters()
    {
        using var provider = Build("live", ("WEBHOOK_ALLOW_PRIVATE_TARGETS", "true")).BuildServiceProvider();

        var types = provider.GetServices<ICrmConnector>().Select(c => c.GetType()).ToHashSet();
        Assert.Equal([typeof(HubSpotConnector), typeof(SalesforceConnector), typeof(ZohoConnector), typeof(FreshsalesConnector)], types);
        Assert.IsType<HttpOAuthTokenClient>(provider.GetRequiredService<IOAuthTokenClient>());
        Assert.True(provider.GetRequiredService<WebhookTargetGuard>().AllowPrivate);
    }

    [Fact]
    public void Rabbit_consumers_are_registered_when_a_broker_is_configured()
    {
        var services = Build("fake", ("RABBITMQ_URL", "amqp://guest:guest@127.0.0.1:1/"));

        Assert.Contains(services, d => d.ServiceType == typeof(IMessageHandler<BriefReady>));
        Assert.Contains(services, d => d.ServiceType == typeof(IMessageHandler<SessionCompleted>));
        Assert.Contains(services, d => d.ServiceType == typeof(IMessageHandler<SessionEventBatch>));
    }

    [Fact]
    public void Production_refuses_the_plaintext_secret_store()
    {
        var config = Config("live", ("DEPLOYMENT_ENVIRONMENT", "prod"), ("RABBITMQ_URL", "amqp://x"),
            ("PUBLIC_BASE_URL", "https://api.demo.test"));
        var services = new ServiceCollection().AddLogging();
        services.AddIntegrations(config);
        using var provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<DemoAgent.Shared.Secrets.ISecretStore>());
    }

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddConfiguration(Config("fake"));
        builder.Services.AddIntegrations(builder.Configuration);
        builder.Services.AddSingleton<IOpsQueries>(new FakeOps());
        builder.Services.RemoveAll<IHostedService>();
        var app = builder.Build();
        app.MapDemoAgentHealth();
        app.MapOAuthCallback();
        await app.StartAsync();
        return app;
    }

    private IServiceCollection Build(string connectors, params (string Key, string Value)[] extra)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddIntegrations(Config(connectors, extra));
        return services;
    }

    private IConfiguration Config(string connectors, params (string Key, string Value)[] extra)
    {
        var values = new Dictionary<string, string?>
        {
            ["DEPLOYMENT_ENVIRONMENT"] = "test", ["POSTGRES_CONNECTION"] = Unreachable, ["POSTGRES_OPS_CONNECTION"] = Unreachable,
            ["CRM_CONNECTORS"] = connectors, ["SECRET_STORE_PATH"] = _vault, ["ADMIN_CONSOLE_URL"] = "https://console.demo.test",
        };
        foreach (var (key, value) in extra)
        {
            values[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
