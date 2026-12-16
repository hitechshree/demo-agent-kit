using DemoAgent.Ingestion.Chunking;
using DemoAgent.Ingestion.Crawling;
using DemoAgent.Ingestion.Data;
using DemoAgent.Ingestion.Fetching;
using DemoAgent.Ingestion.Jobs;
using DemoAgent.Ingestion.Messaging;
using DemoAgent.Ingestion.Sweeping;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Embeddings;
using DemoAgent.Shared.Hosting;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Security;
using DemoAgent.Shared.Storage;
using DemoAgent.Shared.Telemetry;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace DemoAgent.Ingestion;

/// <summary>
/// Service registration of the Ingestion service (task 1.8, ADR 0017): one consumer of <c>knowledge.ingest</c>
/// (prefetch 1, one job at a time), the crawler, parsers, chunker, embeddings and the app-role store, plus the sweeper
/// for sources stuck in <c>ingesting</c> (ADR 0040), whose only cross-tenant read uses the ops role.
/// </summary>
public static class IngestionSetup
{
    public static IServiceCollection AddIngestion(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var connection = Require(configuration, "POSTGRES_CONNECTION");
        var rabbit = Require(configuration, "RABBITMQ_URL");
        var opsConnection = Require(configuration, "POSTGRES_OPS_CONNECTION");
        var limits = new IngestionLimits();
        var sweep = IngestSweepOptions.FromConfiguration(configuration, limits.JobTimeout);
        var developmentLike = DeploymentEnvironment.IsDevelopmentLike(configuration);
        if (!developmentLike && string.IsNullOrWhiteSpace(configuration["OBJECT_STORE_ENDPOINT"]))
        {
            // Uploaded files live in the object store; the file store is a local/dev/test stand-in (ADR 0015).
            throw new InvalidOperationException("The file object store is for local, dev and test only; configure OBJECT_STORE_ENDPOINT.");
        }

        services.AddDemoAgentTelemetry(configuration, "ingestion");
        services.AddDemoAgentEmbeddings(configuration);
        services.AddSingleton(_ =>
        {
            var builder = new NpgsqlDataSourceBuilder(connection);
            builder.UseVector();
            return builder.Build();
        });
        services.AddSingleton<IKnowledgeStore, NpgsqlKnowledgeStore>();
        services.AddSingleton<IObjectStore>(_ => new FileObjectStore(
            configuration["OBJECT_STORE_PATH"] is { Length: > 0 } root ? root : "run/objects"));
        services.AddSingleton(new UrlPolicy(allowPrivate: developmentLike));
        services.AddSingleton(new FetchLimits { AllowPrivateAddresses = developmentLike });
        services.AddSingleton<IResourceFetcher, HttpResourceFetcher>();
        services.AddSingleton(limits);
        services.AddSingleton(new Chunker());
        services.AddSingleton<SiteCrawler>();
        services.AddSingleton<SitemapReader>();
        services.AddSingleton<DocumentCollector>();
        services.AddScoped<IngestionJob>();
        services.AddScoped<IMessageHandler<IngestKnowledgeSource>, IngestKnowledgeSourceHandler>();
        services.AddSingleton(sp => new RabbitMqConnection(rabbit, "ingestion", sp.GetRequiredService<ILogger<RabbitMqConnection>>()));
        services.AddHostedService(sp =>
            ActivatorUtilities.CreateInstance<RabbitMqConsumer<IngestKnowledgeSource>>(sp, KnowledgeQueues.Ingest, (ushort)1));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IMessagePublisher, RabbitMqPublisher>();
        services.AddSingleton<IIngestRequeue, RabbitMqIngestRequeue>();
        services.AddSingleton<IStuckSourceFinder>(_ => new NpgsqlStuckSourceFinder(NpgsqlDataSource.Create(opsConnection)));
        services.AddSingleton(sweep);
        services.AddSingleton<IngestSweeper>();
        services.AddHostedService<IngestSweeperService>();
        services.AddDemoAgentHealth()
            .AddCheck<RabbitMqHealthCheck>("rabbitmq", tags: [ServiceHosting.ReadyTag])
            .AddCheck<PostgresHealthCheck>("postgres", tags: [ServiceHosting.ReadyTag]);
        return services;
    }

    private static string Require(IConfiguration configuration, string name) =>
        configuration[name] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"The Ingestion service needs {name}.");
}
