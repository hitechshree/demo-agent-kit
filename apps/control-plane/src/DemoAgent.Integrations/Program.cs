using DemoAgent.Integrations;
using DemoAgent.Integrations.OAuth;
using DemoAgent.Shared.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddDeploymentEnvironment();
builder.Services.AddIntegrations(builder.Configuration);

await using var app = builder.Build();
app.MapDemoAgentHealth();
app.MapOAuthCallback();
await app.RunAsync();

/// <summary>Entry point; public for WebApplicationFactory in the integration tests.</summary>
public partial class Program;
