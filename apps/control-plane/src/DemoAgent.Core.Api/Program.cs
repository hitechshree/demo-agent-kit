using DemoAgent.Shared.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDemoAgentHealth();

var app = builder.Build();
app.MapDemoAgentHealth();

await app.RunAsync();
