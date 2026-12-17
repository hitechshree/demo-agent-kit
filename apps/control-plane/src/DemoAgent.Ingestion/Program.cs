using DemoAgent.Ingestion;
using DemoAgent.Shared.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddDeploymentEnvironment();
builder.Services.AddIngestion(builder.Configuration);

await using var app = builder.Build();
app.MapDemoAgentHealth();
await app.RunAsync();
