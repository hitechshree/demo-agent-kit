using DemoAgent.Integrations.Crm;
using DemoAgent.Integrations.Data;
using DemoAgent.Integrations.Messaging;
using DemoAgent.Integrations.OAuth;
using DemoAgent.Integrations.Webhooks;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Hosting;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Telemetry;
using Npgsql;

namespace DemoAgent.Integrations;

/// <summary>Service registration of Integrations, shared by Program and the tests (ADR 0026).</summary>
public static class IntegrationsSetup
{
    public const string BriefReadyQueue = "brief.ready";
    public const string CompletedQueue = "session.completed.integrations";
    public const string EventsQueue = "session.events.integrations";
    public const string WebhookClient = "webhooks";

    public static IServiceCollection AddIntegrations(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.Get<IntegrationsOptions>() ?? new IntegrationsOptions();
        var developmentLike = DeploymentEnvironment.IsDevelopmentLike(configuration);
        RequireSettings(options, developmentLike);
        services.Configure<IntegrationsOptions>(configuration);
        services.AddDemoAgentTelemetry(configuration, "integrations");
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IntegrationsMetrics>();

        services.AddSingleton(_ => NpgsqlDataSource.Create(options.AppConnection!));
        services.AddSingleton<IIntegrationStore, PostgresIntegrationStore>();
        services.AddSingleton<IOpsQueries>(_ => new PostgresOpsQueries(NpgsqlDataSource.Create(options.OpsConnection!)));
        services.AddSingleton<ISecretStore>(_ => developmentLike
            ? new FileSecretStore(options.SecretStorePath)
            : throw new InvalidOperationException(
                "The plaintext file secret store is for local, dev and test only; configure a vault adapter (SECRET_STORE_KIND)."));

        AddCrm(services, options);
        AddWebhooks(services, options, developmentLike);

        if (!string.IsNullOrWhiteSpace(options.RabbitMqUrl))
        {
            services.AddSingleton(sp => new RabbitMqConnection(options.RabbitMqUrl, "integrations",
                sp.GetRequiredService<ILogger<RabbitMqConnection>>()));
            services.AddScoped<IMessageHandler<BriefReady>, BriefReadyHandler>();
            services.AddScoped<IMessageHandler<SessionCompleted>, SessionCompletedWebhookHandler>();
            services.AddScoped<IMessageHandler<SessionEventBatch>, SessionEventsWebhookHandler>();
            services.AddHostedService(sp => ActivatorUtilities.CreateInstance<RabbitMqConsumer<BriefReady>>(sp, BriefReadyQueue));
            services.AddHostedService(sp => ActivatorUtilities.CreateInstance<RabbitMqConsumer<SessionCompleted>>(sp, CompletedQueue));
            services.AddHostedService(sp => ActivatorUtilities.CreateInstance<RabbitMqConsumer<SessionEventBatch>>(sp, EventsQueue));
            services.AddDemoAgentHealth().AddCheck<RabbitMqHealthCheck>("rabbitmq", tags: [ServiceHosting.ReadyTag]);
        }

        services.AddDemoAgentHealth().AddCheck<PostgresHealthCheck>("postgres", tags: [ServiceHosting.ReadyTag]);
        return services;
    }

    private static void AddCrm(IServiceCollection services, IntegrationsOptions options)
    {
        if (options.FakeConnectors)
        {
            foreach (var type in Shared.Integrations.OAuthProviders.CrmTypes)
            {
                services.AddSingleton<ICrmConnector>(new FakeCrmConnector(type));
            }

            services.AddSingleton<IOAuthTokenClient, FakeOAuthTokenClient>();
        }
        else
        {
            var timeout = TimeSpan.FromSeconds(Math.Clamp(options.CrmHttpTimeoutSeconds, 5, 120));
            services.AddHttpClient<HubSpotConnector>(c => c.Timeout = timeout).ConfigurePrimaryHttpMessageHandler(NoRedirects);
            services.AddHttpClient<SalesforceConnector>(c => c.Timeout = timeout).ConfigurePrimaryHttpMessageHandler(NoRedirects);
            services.AddHttpClient<ZohoConnector>(c => c.Timeout = timeout).ConfigurePrimaryHttpMessageHandler(NoRedirects);
            services.AddHttpClient<FreshsalesConnector>(c => c.Timeout = timeout).ConfigurePrimaryHttpMessageHandler(NoRedirects);
            services.AddSingleton<ICrmConnector>(sp => sp.GetRequiredService<HubSpotConnector>());
            services.AddSingleton<ICrmConnector>(sp => sp.GetRequiredService<SalesforceConnector>());
            services.AddSingleton<ICrmConnector>(sp => sp.GetRequiredService<ZohoConnector>());
            services.AddSingleton<ICrmConnector>(sp => sp.GetRequiredService<FreshsalesConnector>());
            services.AddHttpClient<IOAuthTokenClient, HttpOAuthTokenClient>(c => c.Timeout = timeout)
                .ConfigurePrimaryHttpMessageHandler(NoRedirects)
                .AddTypedClient<IOAuthTokenClient>(http => new HttpOAuthTokenClient(http, options.Client));
        }

        services.AddSingleton<CrmConnectorRegistry>();
        services.AddSingleton<CrmCredentials>();
        services.AddSingleton<CrmSyncService>();
        services.AddSingleton<OAuthInstallService>();
    }

    private static void AddWebhooks(IServiceCollection services, IntegrationsOptions options, bool developmentLike)
    {
        var guard = new WebhookTargetGuard(developmentLike && options.WebhookAllowPrivateTargets);
        services.AddSingleton(guard);
        services.AddHttpClient(WebhookClient, c => c.Timeout = TimeSpan.FromSeconds(Math.Clamp(options.WebhookTimeoutSeconds, 1, 30)))
            .ConfigurePrimaryHttpMessageHandler(guard.CreateHandler);
        services.AddSingleton(sp => new WebhookSender(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(WebhookClient), guard, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<WebhookEnqueuer>();
        services.AddScoped<WebhookDeliveryProcessor>();
        services.AddHostedService<WebhookDispatcher>();
    }

    private static SocketsHttpHandler NoRedirects() => new() { AllowAutoRedirect = false };

    /// <summary>Settings Integrations cannot work without, checked at startup.</summary>
    public static void RequireSettings(IntegrationsOptions options, bool developmentLike)
    {
        ArgumentNullException.ThrowIfNull(options);
        var missing = new (string Name, string? Value)[]
        {
            ("POSTGRES_CONNECTION", options.AppConnection), ("POSTGRES_OPS_CONNECTION", options.OpsConnection),
        }.Where(s => string.IsNullOrWhiteSpace(s.Value)).Select(s => s.Name).ToList();
        if (!developmentLike && string.IsNullOrWhiteSpace(options.RabbitMqUrl))
        {
            missing.Add("RABBITMQ_URL");
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException("Integrations needs " + string.Join(", ", missing) + ".");
        }

        if (!options.FakeConnectors && !string.Equals(options.CrmConnectors, "live", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("CRM_CONNECTORS must be fake or live.");
        }

        if (!developmentLike && options.FakeConnectors)
        {
            throw new InvalidOperationException("CRM_CONNECTORS=fake is for local, dev and test only.");
        }

        foreach (var (name, value) in new[]
                 {
                     ("PUBLIC_BASE_URL", options.PublicBaseUrl), ("ADMIN_CONSOLE_URL", options.AdminConsoleUrl),
                     ("SALESFORCE_LOGIN_URL", options.SalesforceLoginUrl), ("ZOHO_ACCOUNTS_URL", options.ZohoAccountsUrl),
                 })
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (!developmentLike && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException($"{name} must be an absolute URL (https outside local, dev and test).");
            }
        }

        if (!Crm.CrmHosts.IsZohoAccountsServer(options.ZohoAccountsUrl))
        {
            throw new InvalidOperationException("ZOHO_ACCOUNTS_URL must be a Zoho accounts server, e.g. https://accounts.zoho.eu.");
        }
    }
}
