using DemoAgent.Meetings;
using DemoAgent.Shared.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddDeploymentEnvironment();
builder.Services.AddMeetings(builder.Configuration);

await using var app = builder.Build();
app.UseMeetings();
await app.RunAsync();

/// <summary>Entry point; public for the API tests' WebApplicationFactory.</summary>
public partial class Program;
