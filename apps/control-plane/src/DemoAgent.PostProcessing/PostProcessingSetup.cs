using DemoAgent.Shared.Email;
using DemoAgent.PostProcessing.Briefs;
using DemoAgent.PostProcessing.Delivery;
using DemoAgent.PostProcessing.Llm;
using DemoAgent.PostProcessing.Messaging;
using DemoAgent.PostProcessing.Sessions;
using DemoAgent.PostProcessing.Transcripts;
using DemoAgent.PostProcessing.Metering;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Hosting;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Storage;
using DemoAgent.Shared.Telemetry;
using DemoAgent.Shared.Metering;
using Npgsql;

namespace DemoAgent.PostProcessing;

/// <summary>Service registration of PostProcessing, shared by Program and the tests (ADR 0019).</summary>
public static class PostProcessingSetup
{
    public const string CompletedQueue = "session.completed.postprocessing";
    public const string MeetingStateQueue = "meeting.state.postprocessing";
    public const string SessionsBucket = "sessions";
    public const string SlackClient = "slack";
    public const string LlmClient = "llm";

    public static IServiceCollection AddPostProcessing(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.Get<PostProcessingOptions>() ?? new PostProcessingOptions();
        var developmentLike = DeploymentEnvironment.IsDevelopmentLike(configuration);
        RequireSettings(options, developmentLike);
        services.Configure<PostProcessingOptions>(configuration);
        services.AddDemoAgentTelemetry(configuration, "postprocessing");
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<PostProcessingMetrics>();

        services.AddSingleton(_ => NpgsqlDataSource.Create(options.AppConnection!));
        services.AddSingleton<ISessionDataStore, PostgresSessionDataStore>();
        services.AddSingleton<IObjectStore>(_ => new FileObjectStore(Path.Combine(options.ObjectStorePath, SessionsBucket)));
        services.AddSingleton<ISecretStore>(_ => developmentLike
            ? new FileSecretStore(options.SecretStorePath)
            : throw new InvalidOperationException(
                "The plaintext file secret store is for local, dev and test only; configure a vault adapter (SECRET_STORE_KIND)."));

        var endpoint = LlmEndpoint.FromSettings(options.StrongModel, options.OllamaBaseUrl, options.OpenAiApiKey,
            options.SarvamApiKey, options.SarvamBaseUrl);
        services.AddHttpClient(LlmClient, c => c.Timeout = TimeSpan.FromSeconds(options.LlmTimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        var retry = TransientHttpRetry.Create(options.LlmMaxRetries);
        services.AddSingleton<ILlmClient>(sp => new OpenAiCompatibleLlmClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(LlmClient), endpoint, retry));
        services.AddHttpClient(SlackClient, c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<ISlackNotifier>(sp => new SlackWebhookNotifier(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(SlackClient), options.SlackHosts));
        services.AddSingleton<IEmailSender>(_ => new SmtpEmailSender(options.SmtpUrl, options.SmtpFrom));

        services.AddSingleton<BriefSchema>();
        services.AddSingleton<TranscriptSource>();
        services.AddSingleton<BriefGenerator>();
        services.AddSingleton<BriefService>();
        services.AddSingleton<BriefDelivery>();
        services.AddSingleton(new PlanAllowances(options.PlanMinutesAllowance));
        services.AddSingleton<IUsageStore, PostgresUsageStore>();
        services.AddSingleton<UsageMeter>();

        services.AddSingleton(sp => new RabbitMqConnection(options.RabbitMqUrl!, "postprocessing",
            sp.GetRequiredService<ILogger<RabbitMqConnection>>()));
        services.AddSingleton<IMessagePublisher, RabbitMqPublisher>();
        services.AddScoped<SessionCompletedHandler>();
        services.AddScoped<IMessageHandler<SessionCompleted>>(sp => sp.GetRequiredService<SessionCompletedHandler>());
        services.AddScoped<IMessageHandler<MeetingBotStateChanged>, MeetingEndedHandler>();
        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<RabbitMqConsumer<SessionCompleted>>(sp, CompletedQueue));
        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<RabbitMqConsumer<MeetingBotStateChanged>>(sp, MeetingStateQueue));

        services.AddDemoAgentHealth()
            .AddCheck<RabbitMqHealthCheck>("rabbitmq", tags: [ServiceHosting.ReadyTag])
            .AddCheck<PostgresHealthCheck>("postgres", tags: [ServiceHosting.ReadyTag]);
        return services;
    }

    /// <summary>Settings PostProcessing cannot work without, checked at startup.</summary>
    public static void RequireSettings(PostProcessingOptions options, bool developmentLike)
    {
        ArgumentNullException.ThrowIfNull(options);
        var missing = new (string Name, string? Value)[]
        {
            ("POSTGRES_CONNECTION", options.AppConnection), ("RABBITMQ_URL", options.RabbitMqUrl),
        }.Where(s => string.IsNullOrWhiteSpace(s.Value)).Select(s => s.Name).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("PostProcessing needs " + string.Join(", ", missing) + ".");
        }

        if (options.LlmTimeoutSeconds is < 5 or > 300)
        {
            throw new InvalidOperationException("BRIEF_LLM_TIMEOUT_SECONDS must be between 5 and 300.");
        }

        if (options.LlmMaxRetries is < 0 or > 5)
        {
            throw new InvalidOperationException("BRIEF_LLM_MAX_RETRIES must be between 0 and 5.");
        }

        if (options.SettleSeconds is < 0 or > 60)
        {
            throw new InvalidOperationException("BRIEF_SETTLE_SECONDS must be between 0 and 60.");
        }

        if (!developmentLike && !options.AdminConsoleUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("ADMIN_CONSOLE_URL must use https:// outside local, dev and test.");
        }
    }
}
