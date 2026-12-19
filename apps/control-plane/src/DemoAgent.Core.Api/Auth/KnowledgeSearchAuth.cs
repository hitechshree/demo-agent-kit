using DemoAgent.Shared.Auth;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace DemoAgent.Core.Api.Auth;

/// <summary>
/// The one route both kinds of caller use (ADR 0017): admin tokens (default scheme, viewer and up) and worker JWTs
/// (Worker scheme, when WORKER_TOKEN_SIGNING_KEY is set). The policy only admits either; the endpoint decides which
/// one it is by authenticating the Worker scheme itself, so a worker-looking claim in an admin token gains nothing.
/// </summary>
public static class KnowledgeSearchAuth
{
    public const string Policy = "knowledge-search";

    public static IServiceCollection AddKnowledgeSearchAuth(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var workers = !string.IsNullOrWhiteSpace(configuration["WORKER_TOKEN_SIGNING_KEY"]);
        var roles = Roles.AtLeast(Roles.Viewer);
        services.AddAuthorizationBuilder().AddPolicy(Policy, p =>
        {
            p.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
            if (workers)
            {
                p.AddAuthenticationSchemes(WorkerAuth.Scheme);
            }

            p.RequireAuthenticatedUser();
            p.RequireAssertion(ctx => roles.Any(ctx.User.IsInRole)
                || (workers && ctx.User.HasClaim(WorkerTokens.ScopeClaim, WorkerTokens.Scope)));
        });
        return services;
    }

    /// <summary>Whether worker tokens are accepted at all (no signing key: local/dev/test only).</summary>
    public static bool WorkerSchemeRegistered(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        var configuration = services.GetRequiredService<IConfiguration>();
        return !string.IsNullOrWhiteSpace(configuration["WORKER_TOKEN_SIGNING_KEY"]);
    }
}
