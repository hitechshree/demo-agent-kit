using System.Text.Json;
using DemoAgent.Meetings.Api;
using DemoAgent.Meetings.Data;
using DemoAgent.Meetings.EntryPoints;
using DemoAgent.Meetings.Messaging;
using DemoAgent.Meetings.Notifications;
using DemoAgent.Meetings.Scheduling;
using DemoAgent.Meetings.Security;
using DemoAgent.Meetings.Transport;
using DemoAgent.Meetings.Webhooks;
using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Data;
using DemoAgent.Shared.Hosting;
using DemoAgent.Shared.Http;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Metering;
using DemoAgent.Shared.Redis;
using DemoAgent.Shared.Secrets;
using DemoAgent.Shared.Telemetry;
using DemoAgent.Shared.Tenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Quartz;
using StackExchange.Redis;

namespace DemoAgent.Meetings;

/// <summary>Service registration and request pipeline of DemoAgent.Meetings, shared by Program and the tests (ADR 0024).</summary>
public static class MeetingsSetup
{
    /// <summary>Test-only switch: no Quartz scheduler (tests run the sweep and jobs directly).</summary>
    public const string DisableSchedulerKey = "Meetings:DisableScheduler";
    public const string DataProtectionApplication = "demoagent-meetings";
    private static readonly string[] Viewer = ["viewer", "editor", "admin", "owner"];
    private static readonly string[] Editor = ["editor", "admin", "owner"];
    private static readonly string[] Admin = ["admin", "owner"];

    public static IServiceCollection AddMeetings(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = configuration.Get<MeetingsOptions>() ?? new MeetingsOptions();
        var developmentLike = DeploymentEnvironment.IsDevelopmentLike(configuration);
        RequireSettings(options, developmentLike);
        services.Configure<MeetingsOptions>(configuration);
        services.TryAddSingletonTimeProvider();
        services.AddDemoAgentProblemShape();
        services.AddExceptionHandler<MeetingsExceptionHandler>();
        services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
        services.AddDemoAgentJwt(configuration);
        services.AddAuthorizationBuilder()
            .AddPolicy(MeetingEndpoints.ViewerPolicy, p => p.RequireRole(Viewer))
            .AddPolicy(MeetingEndpoints.EditorPolicy, p => p.RequireRole(Editor))
            .AddPolicy(EntryPointEndpoints.AdminPolicy, p => p.RequireRole(Admin));

        AddDatabase(services, options);
        AddSecretsAndDataProtection(services, options, developmentLike);
        AddProvider(services, options);
        AddMessaging(services, options);
        services.AddSingleton<INotifier, LoggingNotifier>();
        services.AddSingleton(_ => new PlanAllowances(configuration[PlanAllowances.SettingName]));
        services.AddMetrics();
        services.AddDemoAgentTelemetry(configuration, "meetings");
        services.AddSingleton<MeetingsMetrics>();
        services.AddScoped<MeetingBotService>();
        services.AddSingleton<MeetingSweep>();
        services.AddSingleton<IMeetingScheduler, QuartzMeetingScheduler>();
        services.AddEntryPoints(options);
        AddScheduler(services, configuration, options);
        return services;
    }

    public static WebApplication UseMeetings(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseAuthentication();
        app.Use(async (context, next) =>
        {
            // The tenant comes only from the validated token (hard rule 7).
            if (context.User.Identity?.IsAuthenticated == true)
            {
                if (!Guid.TryParse(context.User.FindFirst(JwtSetup.TenantClaim)?.Value, out var tenant) || tenant == Guid.Empty)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                context.RequestServices.GetRequiredService<TenantContext>().Set(tenant);
            }

            await next(context).ConfigureAwait(false);
        });
        app.UseAuthorization();
        app.MapDemoAgentHealth();
        app.MapMeetingBots();
        app.MapMeetingWebhook();
        app.UseEntryPoints();
        return app;
    }

    /// <summary>Settings the service cannot work without (07-infra-config.md section 2).</summary>
    public static void RequireSettings(MeetingsOptions options, bool developmentLike)
    {
        ArgumentNullException.ThrowIfNull(options);
        var required = new List<(string Name, string? Value)>
        {
            ("POSTGRES_CONNECTION", options.AppConnection), ("POSTGRES_OPS_CONNECTION", options.OpsConnection),
        };
        if (!developmentLike)
        {
            required.Add(("REDIS_URL", options.RedisUrl));
            required.Add(("RABBITMQ_URL", options.RabbitMqUrl));
        }

        var missing = required.Where(s => string.IsNullOrWhiteSpace(s.Value)).Select(s => s.Name).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("The Meetings service needs " + string.Join(", ", missing) + ".");
        }

        if (options.WaitingRoomTimeoutMinutes is < 1 or > 120)
        {
            throw new InvalidOperationException("WAITING_ROOM_TIMEOUT_MIN must be between 1 and 120.");
        }

        if (!Uri.TryCreate(options.PublicBaseUrl, UriKind.Absolute, out var publicBase) || publicBase.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException("PUBLIC_BASE_URL must be an absolute http(s) URL.");
        }
    }

    private static void TryAddSingletonTimeProvider(this IServiceCollection services)
    {
        if (!services.Any(d => d.ServiceType == typeof(TimeProvider)))
        {
            services.AddSingleton(TimeProvider.System);
        }
    }

    private static void AddDatabase(IServiceCollection services, MeetingsOptions options)
    {
        services.AddSingleton(_ => new MeetingsDataSources(CreateDataSource(options.AppConnection!), CreateDataSource(options.OpsConnection!)));
        services.AddSingleton(sp => new OpsStore(sp.GetRequiredService<MeetingsDataSources>().Ops));
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped<TenantConnectionInterceptor>();
        services.AddDbContext<MeetingsDb>((sp, builder) => builder
            .UseNpgsql(sp.GetRequiredService<MeetingsDataSources>().App)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(sp.GetRequiredService<TenantConnectionInterceptor>()));
        services.AddDemoAgentHealth().AddCheck<PostgresHealthCheck>("postgres", tags: [ServiceHosting.ReadyTag]);
    }

    /// <summary>The tenant setting lives on the session, so pooled connections must be reset (ADR 0011).</summary>
    public static NpgsqlDataSource CreateDataSource(string connectionString)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        if (builder.ConnectionStringBuilder.NoResetOnClose || builder.ConnectionStringBuilder.Multiplexing)
        {
            throw new InvalidOperationException("No Reset On Close and Multiplexing are not allowed: the tenant setting could leak.");
        }

        return builder.Build();
    }

    private static void AddSecretsAndDataProtection(IServiceCollection services, MeetingsOptions options, bool developmentLike)
    {
        services.AddSingleton<ISecretStore>(_ => developmentLike
            ? new FileSecretStore(string.IsNullOrWhiteSpace(options.SecretStorePath) ? "/run/secrets/dev-vault.json" : options.SecretStorePath)
            : throw new InvalidOperationException(
                "The plaintext file secret store is for local, dev and test only; configure a vault adapter (SECRET_STORE_KIND)."));
        services.AddDataProtection()
            .SetApplicationName(DataProtectionApplication)
            .UseCryptographicAlgorithms(new AuthenticatedEncryptorConfiguration
            {
                EncryptionAlgorithm = EncryptionAlgorithm.AES_256_GCM,
                ValidationAlgorithm = ValidationAlgorithm.HMACSHA256,
            });
        services.AddOptions<KeyManagementOptions>().Configure<ISecretStore>((o, store) =>
            o.XmlRepository = new SecretStoreXmlRepository(store));
        services.AddSingleton<MeetingUrlProtector>();
    }

    private static void AddProvider(IServiceCollection services, MeetingsOptions options)
    {
        if (options.UsesFakeTransport)
        {
            services.AddSingleton<FakeMeetingTransport>();
            services.AddSingleton<IMeetingTransport>(sp => sp.GetRequiredService<FakeMeetingTransport>());
        }
        else
        {
            var baseAddress = RecallMeetingTransport.BaseAddress(options.RecallRegion);
            services.AddHttpClient<IMeetingTransport, RecallMeetingTransport>(http =>
            {
                http.BaseAddress = baseAddress;
                http.Timeout = TimeSpan.FromSeconds(15);
                http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Token", options.RecallApiKey);
            });
        }

        if (!string.IsNullOrWhiteSpace(options.RecallWebhookSecret))
        {
            services.AddSingleton(new WebhookSignature(options.RecallWebhookSecret));
        }
    }

    private static void AddMessaging(IServiceCollection services, MeetingsOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.RedisUrl))
        {
            services.AddSingleton<IWebhookDeduplicator, MemoryWebhookDeduplicator>();
        }
        else
        {
            var redis = RedisUrl.Parse(options.RedisUrl);
            services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redis));
            services.AddSingleton<IWebhookDeduplicator, RedisWebhookDeduplicator>();
            services.AddDemoAgentHealth().AddCheck<RedisHealthCheck>("redis", tags: [ServiceHosting.ReadyTag]);
        }

        if (string.IsNullOrWhiteSpace(options.RabbitMqUrl))
        {
            services.AddSingleton<IMeetingEvents, LoggingMeetingEvents>();
        }
        else
        {
            var url = options.RabbitMqUrl;
            services.AddSingleton(sp => new RabbitMqConnection(url, "meetings", sp.GetRequiredService<ILogger<RabbitMqConnection>>()));
            services.AddSingleton<IMessagePublisher, RabbitMqPublisher>();
            services.AddSingleton<IMeetingEvents, RabbitMqMeetingEvents>();
            services.AddDemoAgentHealth().AddCheck<RabbitMqHealthCheck>("rabbitmq", tags: [ServiceHosting.ReadyTag]);
        }
    }

    private static void AddScheduler(IServiceCollection services, IConfiguration configuration, MeetingsOptions options)
    {
        services.AddQuartz(q =>
        {
            var sweep = new JobKey("meeting-sweep", "meetings");
            q.AddJob<MeetingSweepJob>(j => j.WithIdentity(sweep));
            q.AddTrigger(t => t.ForJob(sweep).WithIdentity("meeting-sweep", "meetings").StartNow()
                .WithSimpleSchedule(s => s.WithInterval(MeetingSweepJob.Interval).RepeatForever()));
            var poll = new JobKey("calendar-poll", "meetings");
            q.AddJob<EntryPoints.Calendar.CalendarPollJob>(j => j.WithIdentity(poll));
            q.AddTrigger(t => t.ForJob(poll).WithIdentity("calendar-poll", "meetings").StartNow()
                .WithSimpleSchedule(s => s.WithInterval(EntryPointsSetup.PollInterval(options)).RepeatForever()));
        });
        if (!configuration.GetValue<bool>(DisableSchedulerKey))
        {
            services.AddQuartzHostedService(o => o.WaitForJobsToComplete = true);
        }
    }
}
