using System.Text.Json;
using DemoAgent.Orchestrator.Api;
using DemoAgent.Orchestrator.Assignment;
using DemoAgent.Orchestrator.Explore;
using DemoAgent.Orchestrator.Messaging;
using DemoAgent.Orchestrator.Pool;
using DemoAgent.Orchestrator.Sessions;
using DemoAgent.Orchestrator.Tokens;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Egress;
using DemoAgent.Shared.Hosting;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Redis;
using DemoAgent.Shared.Telemetry;
using Npgsql;
using StackExchange.Redis;

namespace DemoAgent.Orchestrator;

/// <summary>Service registration and pipeline of the Orchestrator, shared by Program and the tests (ADR 0014).</summary>
public static class OrchestratorSetup
{
    public const string HeartbeatQueue = "worker.heartbeat";
    public const string CompletedQueue = "session.completed.orchestrator";
    public const int MinApiTokenLength = 32;

    public static IServiceCollection AddOrchestrator(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.Get<OrchestratorOptions>() ?? new OrchestratorOptions();
        RequireSettings(options, DeploymentEnvironment.IsDevelopmentLike(configuration));
        services.Configure<OrchestratorOptions>(configuration);
        services.AddDemoAgentProblemShape();
        services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
        services.AddDemoAgentTelemetry(configuration, "orchestrator");
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<OrchestratorMetrics>();

        var redisOptions = RedisUrl.Parse(options.RedisUrl!);
        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redisOptions));
        services.AddSingleton<IWorkerPool, RedisWorkerPool>();
        services.AddSingleton<IEgressAllowlistStore, RedisEgressAllowlistStore>();
        services.AddSingleton(sp => new RabbitMqConnection(options.RabbitMqUrl!, "orchestrator",
            sp.GetRequiredService<ILogger<RabbitMqConnection>>()));
        services.AddSingleton<IMessagePublisher, RabbitMqPublisher>();
        services.AddSingleton(_ => NpgsqlDataSource.Create(options.OpsConnection!));
        services.AddSingleton<ISessionStore, PostgresSessionStore>();
        services.AddSingleton(sp => new TokenMinter(options.LiveKitApiKey!, options.LiveKitApiSecret!, options.WorkerTokenSigningKey!,
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<AssignmentService>();
        services.AddSingleton<IExplorePool, RedisExplorePool>();
        services.AddSingleton<ExploreAssignmentService>();
        services.AddSingleton<TestJobService>();

        services.AddScoped<IMessageHandler<WorkerHeartbeat>, HeartbeatHandler>();
        services.AddScoped<IMessageHandler<SessionCompleted>, SessionCompletedHandler>();
        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<RabbitMqConsumer<WorkerHeartbeat>>(sp, HeartbeatQueue));
        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<RabbitMqConsumer<SessionCompleted>>(sp, CompletedQueue));
        services.AddHostedService<PoolSweeper>();

        services.AddDemoAgentHealth()
            .AddCheck<RedisHealthCheck>("redis", tags: [ServiceHosting.ReadyTag])
            .AddCheck<RabbitMqHealthCheck>("rabbitmq", tags: [ServiceHosting.ReadyTag])
            .AddCheck<PostgresHealthCheck>("postgres", tags: [ServiceHosting.ReadyTag]);
        return services;
    }

    public static WebApplication UseOrchestrator(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseInternalAuth();
        app.MapDemoAgentHealth();
        app.MapAssignmentEndpoints();
        app.MapExploreAssignmentEndpoints();
        return app;
    }

    /// <summary>Every setting the Orchestrator cannot work without; the secrets come from .env (gen_dev_secrets.py).</summary>
    public static void RequireSettings(OrchestratorOptions options, bool developmentLike)
    {
        ArgumentNullException.ThrowIfNull(options);
        var missing = new (string Name, string? Value)[]
        {
            ("REDIS_URL", options.RedisUrl), ("RABBITMQ_URL", options.RabbitMqUrl), ("POSTGRES_OPS_CONNECTION", options.OpsConnection),
            ("LIVEKIT_API_KEY", options.LiveKitApiKey), ("LIVEKIT_API_SECRET", options.LiveKitApiSecret),
            ("WORKER_TOKEN_SIGNING_KEY", options.WorkerTokenSigningKey), ("ORCHESTRATOR_API_TOKEN", options.ApiToken),
        }.Where(s => string.IsNullOrWhiteSpace(s.Value)).Select(s => s.Name).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("The Orchestrator needs " + string.Join(", ", missing) + ".");
        }

        if (options.AssignTimeoutMs is < 100 or > 30_000)
        {
            throw new InvalidOperationException("ASSIGN_TIMEOUT_MS must be between 100 and 30000.");
        }

        if (options.ApiToken!.Length < MinApiTokenLength || options.ApiToken.Contains('<', StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"ORCHESTRATOR_API_TOKEN must be a generated secret of at least {MinApiTokenLength} characters.");
        }

        if (!developmentLike && !options.VisitorLiveKitUrl.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("LIVEKIT_PUBLIC_URL must use wss:// outside local, dev and test.");
        }
    }
}
