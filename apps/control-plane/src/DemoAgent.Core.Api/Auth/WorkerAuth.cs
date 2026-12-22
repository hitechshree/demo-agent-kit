using DemoAgent.Shared.Auth;

namespace DemoAgent.Core.Api.Auth;

/// <summary>
/// Worker JWTs (03-api.md section 1) as a second bearer scheme, used only by the <c>/internal/v1/worker</c> routes:
/// HS256 with WORKER_TOKEN_SIGNING_KEY, issuer Orchestrator, audience control plane, <c>scope=worker</c>, one session.
/// Admin tokens cannot reach these routes and worker tokens cannot reach admin routes (different scheme and policy).
/// </summary>
public static class WorkerAuth
{
    public const string Scheme = "Worker";
    public const string Policy = "worker";

    /// <summary>Explore workers' job tokens (<c>scope=explore</c>, ADR 0043): only the <c>/internal/v1/worker/explore-job</c> routes.</summary>
    public const string ExplorePolicy = "explore-worker";

    /// <summary>Test-job tokens (ADR 0041): <c>job_id</c> instead of <c>session_id</c>; only the job result route accepts them.</summary>
    public const string JobPolicy = "worker-job";

    public static IServiceCollection AddWorkerAuth(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var key = configuration["WORKER_TOKEN_SIGNING_KEY"];
        if (string.IsNullOrWhiteSpace(key))
        {
            // No key (allowed in local/dev/test only, CoreApiSetup checks): the route exists but nobody can pass it.
            services.AddAuthorizationBuilder().AddPolicy(Policy, p => p.RequireAssertion(_ => false))
                .AddPolicy(ExplorePolicy, p => p.RequireAssertion(_ => false))
                .AddPolicy(JobPolicy, p => p.RequireAssertion(_ => false));
            return services;
        }

        var validation = WorkerTokens.Validation(key); // throws at start-up for a key shorter than 32 bytes
        services.AddAuthentication().AddJwtBearer(Scheme, jwt =>
        {
            jwt.MapInboundClaims = false;
            jwt.RequireHttpsMetadata = false;
            jwt.TokenValidationParameters = validation;
        });
        services.AddAuthorizationBuilder().AddPolicy(Policy, p => p
            .AddAuthenticationSchemes(Scheme)
            .RequireAuthenticatedUser()
            .RequireClaim(WorkerTokens.ScopeClaim, WorkerTokens.Scope)
            .RequireClaim(WorkerTokens.SessionClaim)
            .RequireClaim(WorkerTokens.TenantClaim))
            .AddPolicy(ExplorePolicy, p => p
                .AddAuthenticationSchemes(Scheme)
                .RequireAuthenticatedUser()
                .RequireClaim(WorkerTokens.ScopeClaim, WorkerTokens.ExploreScope)
                .RequireClaim(WorkerTokens.JobClaim)
                .RequireClaim(WorkerTokens.TenantClaim))
            .AddPolicy(JobPolicy, p => p
                .AddAuthenticationSchemes(Scheme)
                .RequireAuthenticatedUser()
                .RequireClaim(WorkerTokens.ScopeClaim, WorkerTokens.Scope)
                .RequireClaim(WorkerTokens.JobClaim)
                .RequireClaim(WorkerTokens.TenantClaim));
        return services;
    }

    /// <summary>The job and tenant a validated job token (test job or explore job) is for.</summary>
    public static (Guid Job, Guid Tenant)? JobClaims(System.Security.Claims.ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return Guid.TryParse(user.FindFirst(WorkerTokens.JobClaim)?.Value, out var job) && job != Guid.Empty
            && Guid.TryParse(user.FindFirst(WorkerTokens.TenantClaim)?.Value, out var tenant) && tenant != Guid.Empty
            ? (job, tenant)
            : null;
    }

    /// <summary>The session and tenant a validated worker token is for.</summary>
    public static (Guid Session, Guid Tenant)? Claims(System.Security.Claims.ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return Guid.TryParse(user.FindFirst(WorkerTokens.SessionClaim)?.Value, out var session) && session != Guid.Empty
            && Guid.TryParse(user.FindFirst(WorkerTokens.TenantClaim)?.Value, out var tenant) && tenant != Guid.Empty
            ? (session, tenant)
            : null;
    }
}
