using DemoAgent.Core.Api;
using DemoAgent.Core.Api.Cli;
using DemoAgent.Core.Api.Data;

var builder = WebApplication.CreateBuilder(args);
// ASP.NET Core maps ASPNETCORE_ENVIRONMENT onto the "ENVIRONMENT" key, so the deployment environment from .env is
// read raw. Only set when present, so hosts and tests can supply it through configuration instead.
if (Environment.GetEnvironmentVariable("ENVIRONMENT") is { Length: > 0 } deployment)
{
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        [DatabaseCommands.DeploymentEnvironmentKey] = deployment,
    });
}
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
