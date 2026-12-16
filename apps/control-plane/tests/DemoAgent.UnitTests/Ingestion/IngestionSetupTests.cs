extern alias ingestion;
using ingestion::DemoAgent.Ingestion;
using ingestion::DemoAgent.Ingestion.Jobs;
using ingestion::DemoAgent.Ingestion.Sweeping;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DemoAgent.UnitTests.Ingestion;

public sealed class IngestionSetupTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["DEPLOYMENT_ENVIRONMENT"] = "test",
            ["POSTGRES_CONNECTION"] = "Host=127.0.0.1;Port=1;Database=x;Username=demoagent_app;Password=unused",
            ["RABBITMQ_URL"] = "amqp://guest:guest@127.0.0.1:1/",
            ["POSTGRES_OPS_CONNECTION"] = "Host=127.0.0.1;Port=1;Database=x;Username=demoagent_ops;Password=unused",
        };
        foreach (var (key, value) in overrides)
        {
            values[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public async Task Registers_the_consumer_job_and_handler()
    {
        var services = new ServiceCollection().AddLogging();
        var configuration = Config();
        services.AddSingleton(configuration);
        services.AddIngestion(configuration);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IngestionJob>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IMessageHandler<IngestKnowledgeSource>>());
        Assert.Contains(provider.GetServices<IHostedService>(), s => s is RabbitMqConsumer<IngestKnowledgeSource>);
        Assert.Contains(provider.GetServices<IHostedService>(), s => s is IngestSweeperService);
        Assert.Equal(TimeSpan.FromMinutes(30), provider.GetRequiredService<IngestSweepOptions>().StuckTimeout);
    }

    [Theory]
    [InlineData("POSTGRES_CONNECTION", null, "POSTGRES_CONNECTION")]
    [InlineData("RABBITMQ_URL", "", "RABBITMQ_URL")]
    [InlineData("DEPLOYMENT_ENVIRONMENT", "production", "OBJECT_STORE_ENDPOINT")]
    [InlineData("POSTGRES_OPS_CONNECTION", "", "POSTGRES_OPS_CONNECTION")]
    [InlineData("INGEST_STUCK_TIMEOUT_MINUTES", "10", "INGEST_STUCK_TIMEOUT_MINUTES")]
    public void Refuses_missing_settings(string key, string? value, string message)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddIngestion(Config((key, value))));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }
}
