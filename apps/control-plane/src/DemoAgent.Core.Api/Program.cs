using DemoAgent.Core.Api;
using DemoAgent.Core.Api.Cli;
using DemoAgent.Core.Api.Data;
using DemoAgent.Shared.Hosting;

var builder = WebApplication.CreateBuilder(args);
// Only set when present, so hosts and tests can supply it through configuration instead.
builder.Configuration.AddDeploymentEnvironment();
builder.Services.AddCoreApi(builder.Configuration);
if (!DatabaseCommands.IsCommand(args)
    && !string.IsNullOrWhiteSpace(builder.Configuration["POSTGRES_OPS_CONNECTION"]))
{
    builder.Services.AddHostedService<PartitionMaintenanceService>();
}

await using var app = builder.Build();
if (DatabaseCommands.IsCommand(args))
{
    return await DatabaseCommands.RunAsync(args[0], app.Services, app.Lifetime.ApplicationStopping);
}

app.UseCoreApi();
await app.RunAsync();
return 0;

/// <summary>Entry point; public for the API tests' WebApplicationFactory.</summary>
public partial class Program;
