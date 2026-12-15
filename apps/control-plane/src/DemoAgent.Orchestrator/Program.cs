using DemoAgent.Orchestrator;
using DemoAgent.Shared.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddDeploymentEnvironment();
builder.Services.AddOrchestrator(builder.Configuration);

await using var app = builder.Build();
app.UseOrchestrator();
await app.RunAsync();
