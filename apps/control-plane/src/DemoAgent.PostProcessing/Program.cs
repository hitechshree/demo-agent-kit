using DemoAgent.PostProcessing;
using DemoAgent.Shared.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddDeploymentEnvironment();
builder.Services.AddPostProcessing(builder.Configuration);

await using var app = builder.Build();
app.MapDemoAgentHealth();
await app.RunAsync();
