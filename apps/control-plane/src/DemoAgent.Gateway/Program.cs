using DemoAgent.Gateway;
using DemoAgent.Shared.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddDeploymentEnvironment();
builder.Services.AddGateway(builder.Configuration);

await using var app = builder.Build();
app.UseGateway();
await app.RunAsync();
