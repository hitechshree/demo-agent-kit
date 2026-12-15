using DemoAgent.Core.Api.Cli;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Shared.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    [DatabaseCommands.DeploymentEnvironmentKey] = Environment.GetEnvironmentVariable("ENVIRONMENT"),
});
builder.Services.AddDemoAgentHealth();
builder.Services.AddDemoAgentDatabase(builder.Configuration);
builder.Services.AddSingleton<OpsDataSource>();
builder.Services.AddSingleton<SessionEventPartitions>();
builder.Services.AddSingleton<TenantProvisioner>();
builder.Services.AddScoped<DevSeeder>();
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

app.MapDemoAgentHealth();
await app.RunAsync();
return 0;
