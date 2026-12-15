using System.Globalization;
using System.Text.Json;
using System.Threading.RateLimiting;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Endpoints;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Hosting;
using DemoAgent.Shared.Secrets;
using FluentValidation;

namespace DemoAgent.Core.Api;

/// <summary>Service registration and request pipeline of Core.Api, shared by Program and the API tests.</summary>
public static class CoreApiSetup
{
    public static IServiceCollection AddCoreApi(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddDemoAgentHealth();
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
        services.AddSingleton<IWorkerAssigner>(sp => sp.GetRequiredService<UnavailableServices>());
        services.AddSingleton<ISessionControl>(sp => sp.GetRequiredService<UnavailableServices>());
        services.AddSingleton<IAgentJobs>(sp => sp.GetRequiredService<UnavailableServices>());
        services.AddSingleton<IIngestionQueue>(sp => sp.GetRequiredService<UnavailableServices>());
        services.AddSingleton<IObjectStore>(_ => new FileObjectStore(
            configuration["OBJECT_STORE_PATH"] is { Length: > 0 } root ? root : "run/objects"));
        services.AddDemoAgentProblems();
        services.AddDemoAgentAuth(configuration);
        services.AddSessionRateLimit(configuration);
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
        v1.MapProductMaps();
        v1.MapForbiddenRules();
        v1.MapPlaybooks();
        v1.MapKnowledgeSources();
        v1.MapLinks();
        v1.MapSessions();
        v1.MapPrivacy();
        return app;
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
