using DemoAgent.Shared.Http;
using DemoAgent.Shared.Security;
using System.Globalization;
using DemoAgent.Core.Api.Retention;
using DemoAgent.Core.Api.Sessions;
using Microsoft.AspNetCore.HttpOverrides;
using System.Text.Json;
using System.Threading.RateLimiting;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Decks;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Endpoints;
using DemoAgent.Core.Api.Jobs;
using Microsoft.Extensions.DependencyInjection.Extensions;
using DemoAgent.Core.Api.Messaging;
using DemoAgent.Core.Api.Knowledge;
using DemoAgent.Shared.Embeddings;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Egress;
using DemoAgent.Shared.Hosting;
using DemoAgent.Shared.Redis;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Storage;
using DemoAgent.Shared.Telemetry;
using DemoAgent.Shared.Metering;
using DemoAgent.Core.Api.Metering;
using FluentValidation;

namespace DemoAgent.Core.Api;

/// <summary>Service registration and request pipeline of Core.Api, shared by Program and the API tests.</summary>
public static class CoreApiSetup
{
    public static IServiceCollection AddCoreApi(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddDemoAgentHealth();
        services.AddDemoAgentTelemetry(configuration, "core-api");
        services.AddSingleton<SessionEventMetrics>();
        services.AddDemoAgentDatabase(configuration);
        services.AddSingleton<OpsDataSource>();
        services.AddSingleton<SessionEventPartitions>();
        services.AddSingleton<TenantProvisioner>();
        services.AddSingleton<WidgetKeyResolver>();
        services.AddScoped<DevSeeder>();
        services.AddSingleton<ISecretStore>(_ => DeploymentEnvironment.IsDevelopmentLike(configuration)
            ? new FileSecretStore(configuration["SECRET_STORE_PATH"] is { Length: > 0 } path ? path : "/run/secrets/dev-vault.json")
            : throw new InvalidOperationException(
                "The plaintext file secret store is for local, dev and test only; configure a vault adapter (SECRET_STORE_KIND)."));
        services.AddSingleton(_ => new UrlPolicy(allowPrivate: DeploymentEnvironment.IsDevelopmentLike(configuration)));
        services.AddSingleton(_ => new IpHasher(configuration["IP_HASH_KEY"]));
        services.AddSingleton<UnavailableServices>();
        AddWorkerAssigner(services, configuration);
        AddEgressAllowlist(services, configuration);
        AddTenantAdmin(services, configuration);
        AddExploreJobs(services, configuration);
        services.AddSingleton<ISessionControl>(sp => sp.GetRequiredService<UnavailableServices>());
        services.AddSingleton<IAgentJobs>(sp => sp.GetRequiredService<UnavailableServices>());
        // Uploads (knowledge bucket) by default; the retention job and visitor deletion use the sessions bucket.
        services.AddDemoAgentObjectStores(configuration, ObjectBuckets.Knowledge);
        services.AddDemoAgentProblems();
        services.AddDemoAgentAuth(configuration);
        services.AddWorkerAuth(configuration);
        services.AddKnowledgeSearchAuth(configuration);
        services.AddDemoAgentEmbeddings(configuration);
        services.AddScoped<KnowledgeSearch>();
        services.AddSingleton(sp => SlideUrlSigner.Create(configuration["SLIDE_URL_SIGNING_KEY"],
            DeploymentEnvironment.IsDevelopmentLike(configuration), sp.GetService<TimeProvider>() ?? TimeProvider.System));
        AddSessionEventIngest(services, configuration);
        services.AddSessionRateLimit(configuration);
        AddCaptcha(services, configuration);
        AddRetention(services, configuration);
        services.AddSingleton(sp => new ConcurrencyLimits(configuration["PLAN_CONCURRENT_SESSIONS"],
            int.TryParse(configuration["VISITOR_CONCURRENT_SESSIONS"], NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var perVisitor) && perVisitor > 0 ? perVisitor : ConcurrencyLimits.DefaultPerVisitor,
            sp.GetService<TimeProvider>()));
        services.AddSingleton(_ => new PlanAllowances(configuration[PlanAllowances.SettingName]));
        services.AddSingleton(sp => new UsageQuota(sp.GetRequiredService<PlanAllowances>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
        var trusted = configuration["INTERNAL_TRUSTED_NETWORKS"];
        if (string.IsNullOrWhiteSpace(trusted) && !DeploymentEnvironment.IsDevelopmentLike(configuration))
        {
            throw new InvalidOperationException(
                "INTERNAL_TRUSTED_NETWORKS (the Gateway's CIDRs) is required outside local, dev and test.");
        }

        services.Configure<ForwardedHeadersOptions>(o => ConfigureForwarding(o, trusted));
        services.AddValidatorsFromAssemblyContaining<ApiException>(includeInternalTypes: true);
        services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
            o.SerializerOptions.DictionaryKeyPolicy = null;
        });
        services.AddOpenApi("v1", o => o.AddDocumentTransformer((document, _, _) =>
        {
            // Stable document: no request-derived server URL, so the committed spec only changes with the API.
            document.Info.Title = "DemoAgent Core API";
            document.Info.Version = "v1";
            document.Servers?.Clear();
            return Task.CompletedTask;
        }));
        return services;
    }

    public static WebApplication UseCoreApi(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseForwardedHeaders();
        app.UseDemoAgentProblems();
        app.UseAuthentication();
        app.UseTenantFromToken();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapDemoAgentHealth();
        app.MapOpenApi("/v1/openapi.json");
        var v1 = app.MapGroup("/v1");
        v1.MapPersonas();
        v1.MapApps();
        v1.MapOnboarding();
        v1.MapProductMaps();
        v1.MapProductMapImport();
        v1.MapForbiddenRules();
        v1.MapPlaybooks();
        v1.MapKnowledgeSources();
        v1.MapKnowledgeSearch();
        v1.MapDecks();
        v1.MapSlideImages();
        v1.MapLinks();
        v1.MapSessions();
        v1.MapPrivacy();
        v1.MapAuditLog();
        v1.MapLeads();
        v1.MapTenantSettings();
        v1.MapIntegrations();
        v1.MapWebhooks();
        v1.MapJobs();
        v1.MapUsage();
        v1.MapUsers();
        v1.MapOpsTenants();
        app.MapWorkerEndpoints();
        app.MapExploreWorkerEndpoints();
        app.MapWorkerJobEndpoints();
        app.MapWorkerMeetingEndpoints();
        app.MapWorkerDeckEndpoints();
        return app;
    }

    /// <summary>
    /// The <c>session.events</c> consumer (worker event batches) and the knowledge ingest queue (ADR 0017) when
    /// RABBITMQ_URL is set; without it ingest answers 503. RABBITMQ_URL and
    /// WORKER_TOKEN_SIGNING_KEY are required outside local/dev/test, where workers report to this service.
    /// </summary>
    private static void AddSessionEventIngest(IServiceCollection services, IConfiguration configuration)
    {
        var url = configuration["RABBITMQ_URL"];
        if (!DeploymentEnvironment.IsDevelopmentLike(configuration)
            && (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(configuration["WORKER_TOKEN_SIGNING_KEY"])))
        {
            throw new InvalidOperationException("RABBITMQ_URL and WORKER_TOKEN_SIGNING_KEY are required outside local, dev and test.");
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            services.AddSingleton<IIngestionQueue>(sp => sp.GetRequiredService<UnavailableServices>());
            services.AddSingleton<IDeckRenderQueue, UnavailableDeckRenderQueue>();
            return;
        }

        services.AddSingleton(sp => new RabbitMqConnection(url, "core-api", sp.GetRequiredService<ILogger<RabbitMqConnection>>()));
        services.AddSingleton<IMessagePublisher, RabbitMqPublisher>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IIngestionQueue, RabbitMqIngestionQueue>();
        services.AddSingleton<IDeckRenderQueue, RabbitMqDeckRenderQueue>();
        services.AddScoped<IMessageHandler<SessionEventBatch>, SessionEventBatchHandler>();
        services.AddHostedService(sp =>
            ActivatorUtilities.CreateInstance<RabbitMqConsumer<SessionEventBatch>>(sp, SessionEventsQueue));
    }

    /// <summary>Retention job (ADR 0028, 0042; sessions bucket): registered always (tests run it directly), scheduled only when enabled.</summary>
    private static void AddRetention(IServiceCollection services, IConfiguration configuration)
    {
        var options = RetentionOptions.FromConfiguration(configuration);
        services.AddSingleton(options);
        services.AddSingleton<IRetentionStore, PostgresRetentionStore>();
        services.AddSingleton(sp => new RetentionJob(sp.GetRequiredService<IRetentionStore>(),
            sp.GetRequiredKeyedService<IObjectStore>(ObjectBuckets.Sessions),
            sp.GetService<TimeProvider>() ?? TimeProvider.System, sp.GetRequiredService<ILogger<RetentionJob>>()));
        if (options.Enabled)
        {
            services.AddHostedService<RetentionService>();
        }
    }

    /// <summary>Widget CAPTCHA (ADR 0028): the fake verifier in local/dev/test, a fail-closed one elsewhere.</summary>
    private static void AddCaptcha(IServiceCollection services, IConfiguration configuration)
    {
        var raw = configuration["CAPTCHA_SESSIONS_PER_HOUR"];
        var perHour = CaptchaPolicy.DefaultSessionsPerHour;
        if (!string.IsNullOrWhiteSpace(raw)
            && (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out perHour) || perHour < 0))
        {
            throw new InvalidOperationException("CAPTCHA_SESSIONS_PER_HOUR must be a whole number, 0 or more.");
        }

        services.AddSingleton<ICaptchaVerifier>(_ => DeploymentEnvironment.IsDevelopmentLike(configuration)
            ? new FakeCaptchaVerifier() : new UnavailableCaptchaVerifier());
        services.AddSingleton(sp => new CaptchaPolicy(perHour, sp.GetRequiredService<ICaptchaVerifier>(),
            sp.GetService<TimeProvider>()));
    }

    public const string SessionEventsQueue = "session.events";
    private const string ExploreClientName = "orchestrator-explore";

    /// <summary>
    /// Egress allowlist writer (ADR 0044): app allowlists go to Redis (REDIS_URL, required outside local/dev/test) so
    /// the egress proxy applies edits to live sessions. Without REDIS_URL in local/dev/test nothing is written.
    /// </summary>
    private static void AddEgressAllowlist(IServiceCollection services, IConfiguration configuration)
    {
        var url = configuration["REDIS_URL"];
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AppEgressSync>();
        if (string.IsNullOrWhiteSpace(url))
        {
            if (!DeploymentEnvironment.IsDevelopmentLike(configuration))
            {
                throw new InvalidOperationException("REDIS_URL is required outside local, dev and test (egress allowlists).");
            }

            services.AddSingleton<IEgressAllowlistStore, NoEgressAllowlistStore>();
            return;
        }

        var options = RedisUrl.Parse(url);
        services.AddSingleton<IEgressAllowlistStore>(_ =>
            new RedisEgressAllowlistStore(StackExchange.Redis.ConnectionMultiplexer.Connect(options)));
        // Repairs publishes that failed after the database commit (ADR 0044): every app's allowlist is republished
        // from the database on a short interval.
        services.AddSingleton<IAppAllowlistSource, OpsAppAllowlistSource>();
        services.AddHostedService<AppEgressReconciler>();
    }

    /// <summary>
    /// Explorer jobs (ADR 0031, 0043): with ORCHESTRATOR_URL, jobs go to an explore worker through the Orchestrator and the
    /// dispatch sweep offers queued jobs again and fails silent ones; without it (local/dev/test only) the documented
    /// stub leaves them queued for the CLI. In both modes the sweep fails jobs nobody took within an hour, so a stuck job
    /// never blocks the app's next explore (one active job per app). Alerts go to <see cref="IJobNotifier"/> (logging until Integrations, task 3.3).
    /// The weekly explore / nightly replay scheduler runs only with EXPLORE_SCHEDULE_ENABLED=true (ops role).
    /// </summary>
    private static void AddExploreJobs(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<JobDispatchStore>();
        services.AddSingleton<IJobNotifier, LoggingJobNotifier>();
        var url = configuration["ORCHESTRATOR_URL"];
        if (string.IsNullOrWhiteSpace(url))
        {
            services.AddSingleton<IExploreDispatcher, PendingExploreDispatcher>();
        }
        else
        {
            var token = configuration["ORCHESTRATOR_API_TOKEN"] is { Length: > 0 } t
                ? t
                : throw new InvalidOperationException("ORCHESTRATOR_API_TOKEN is required with ORCHESTRATOR_URL.");
            services.AddHttpClient(ExploreClientName, http =>
            {
                http.BaseAddress = new Uri(url);
                http.Timeout = TimeSpan.FromSeconds(10);
            });
            services.AddTransient(sp => new OrchestratorExploreClient(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(ExploreClientName), token));
            services.AddTransient<IExploreDispatcher, OrchestratorExploreDispatcher>();
        }

        services.AddHostedService<ExploreDispatchSweeper>();

        services.AddScoped<JobProgressRecorder>();
        if (string.Equals(configuration["EXPLORE_SCHEDULE_ENABLED"], "true", StringComparison.OrdinalIgnoreCase))
        {
            services.AddHostedService<ExploreScheduleService>();
        }
    }

    /// <summary>
    /// The Orchestrator client when ORCHESTRATOR_URL is set (ORCHESTRATOR_API_TOKEN then required); without it, in
    /// local/dev/test only, session creation answers 503 (no orchestrator).
    /// </summary>
    private static void AddWorkerAssigner(IServiceCollection services, IConfiguration configuration)
    {
        var url = configuration["ORCHESTRATOR_URL"];
        if (string.IsNullOrWhiteSpace(url))
        {
            if (!DeploymentEnvironment.IsDevelopmentLike(configuration))
            {
                throw new InvalidOperationException("ORCHESTRATOR_URL is required outside local, dev and test.");
            }

            services.AddSingleton<IWorkerAssigner>(sp => sp.GetRequiredService<UnavailableServices>());
            services.AddSingleton<ITestJobDispatcher>(sp => sp.GetRequiredService<UnavailableServices>());
            return;
        }

        var token = configuration["ORCHESTRATOR_API_TOKEN"] is { Length: > 0 } t
            ? t
            : throw new InvalidOperationException("ORCHESTRATOR_API_TOKEN is required with ORCHESTRATOR_URL.");
        services.AddHttpClient("orchestrator", http =>
            {
                http.BaseAddress = new Uri(url);
                http.Timeout = TimeSpan.FromSeconds(10);
            })
            .AddTypedClient<IWorkerAssigner>(http => new OrchestratorClient(http, token))
            .AddTypedClient<ITestJobDispatcher>(http => new OrchestratorClient(http, token));
    }

    /// <summary>
    /// Ops tenant API, user administration and invitation email (ADR 0041): the shared SMTP sender (SMTP_URL empty =
    /// email off, invitations are still created), links to ADMIN_CONSOLE_URL; test jobs (login check, playbook test).
    /// </summary>
    private static void AddTenantAdmin(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<Tenants.TenantAdminStore>();
        services.AddSingleton<DemoAgent.Shared.Email.IEmailSender>(_ => new DemoAgent.Shared.Email.SmtpEmailSender(
            configuration["SMTP_URL"], configuration["SMTP_FROM"] is { Length: > 0 } from ? from : "Demo Agent <briefs@demoagent.local>"));
        var console = configuration["ADMIN_CONSOLE_URL"] is { Length: > 0 } url ? url : "http://localhost:4200";
        services.AddSingleton(sp => new Users.InvitationMailer(sp.GetRequiredService<DemoAgent.Shared.Email.IEmailSender>(), console,
            sp.GetRequiredService<ILogger<Users.InvitationMailer>>()));
        services.AddScoped<TestJobs>();
    }

    /// <summary>Dev default (local, dev, test only): private networks. Elsewhere the Gateway's CIDRs must be set.</summary>
    public const string DefaultInternalNetworks = "10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,127.0.0.0/8,::1/128,fc00::/7";

    /// <summary>
    /// The client address is the Gateway's X-Forwarded-For when the call comes from <paramref name="networks"/>, so
    /// rate limits and the address hash see the visitor, not the Gateway.
    /// </summary>
    public static void ConfigureForwarding(ForwardedHeadersOptions options, string? networks)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        var list = string.IsNullOrWhiteSpace(networks) ? DefaultInternalNetworks : networks;
        foreach (var cidr in list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(cidr));
        }
    }

    /// <summary>
    /// Anonymous POST /v1/sessions: WIDGET_RATE_LIMIT_PER_HOUR (default 10, 03-api.md section 2) per client
    /// address, per instance. The Gateway (task 1.3) enforces the shared Redis limits; this keeps Core.Api safe alone.
    /// </summary>
    private static void AddSessionRateLimit(this IServiceCollection services, IConfiguration configuration)
    {
        var limit = int.TryParse(configuration["WIDGET_RATE_LIMIT_PER_HOUR"], NumberStyles.Integer, CultureInfo.InvariantCulture,
            out var configured) && configured > 0 ? configured : 10;
        services.AddRateLimiter(o =>
        {
            o.AddPolicy(SessionCreateEndpoint.RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromHours(1), QueueLimit = 0 }));
            o.OnRejected = async (context, ct) =>
            {
                var retry = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? (int)after.TotalSeconds : 3600;
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.HttpContext.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
                await context.HttpContext.RequestServices.GetRequiredService<IProblemDetailsService>().WriteAsync(
                    new ProblemDetailsContext
                    {
                        HttpContext = context.HttpContext,
                        ProblemDetails = new Microsoft.AspNetCore.Mvc.ProblemDetails
                        {
                            Type = ErrorCodes.TypeBase + ErrorCodes.RateLimited, Status = 429, Title = "Too many requests",
                        },
                    }).ConfigureAwait(false);
            };
        });
    }
}
