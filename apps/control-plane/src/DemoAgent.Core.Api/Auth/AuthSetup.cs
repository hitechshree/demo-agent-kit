using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Tenancy;

namespace DemoAgent.Core.Api.Auth;

/// <summary>
/// JWT bearer authentication against the OIDC issuer and one policy per admin role. The tenant comes only from the
/// validated <c>tenant_id</c> claim (hard rule 7); a token without one is rejected.
/// </summary>
public static class AuthSetup
{
    public const string TenantClaim = JwtSetup.TenantClaim;
    public const string RoleClaim = JwtSetup.RoleClaim;

    public static IServiceCollection AddDemoAgentAuth(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDemoAgentJwt(configuration);
        services.AddAuthorizationBuilder()
            .AddPolicy(Roles.Viewer, p => p.RequireRole(Roles.AtLeast(Roles.Viewer)))
            .AddPolicy(Roles.Editor, p => p.RequireRole(Roles.AtLeast(Roles.Editor)))
            .AddPolicy(Roles.Admin, p => p.RequireRole(Roles.AtLeast(Roles.Admin)))
            .AddPolicy(Roles.Owner, p => p.RequireRole(Roles.AtLeast(Roles.Owner)));
        services.AddOpsAuth();
        services.AddSingleton<TenantAccess>();
        return services;
    }

    /// <summary>
    /// After authentication: put the token's tenant into the scope's <see cref="TenantContext"/>, then refuse a suspended
    /// tenant or a removed user and cap the role by the user row (<see cref="AccessRules"/>, ADR 0041). <c>/v1/ops</c>
    /// calls skip the membership check: they act on the tenant in their path, not on the caller's.
    /// </summary>
    public static WebApplication UseTenantFromToken(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (context.User.Identity?.IsAuthenticated == true)
            {
                if (!Guid.TryParse(context.User.FindFirst(TenantClaim)?.Value, out var tenant) || tenant == Guid.Empty)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                context.RequestServices.GetRequiredService<TenantContext>().Set(tenant);
                var subject = context.User.FindFirst(JwtSetup.SubjectClaim)?.Value;
                if (!context.Request.Path.StartsWithSegments(OpsAuth.PathPrefix, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(subject))
                {
                    var access = await context.RequestServices.GetRequiredService<TenantAccess>()
                        .GetAsync(tenant, subject, context.RequestAborted).ConfigureAwait(false);
                    context.User = AccessRules.Apply(context.User, access);
                }
            }

            await next(context).ConfigureAwait(false);
        });
        return app;
    }
}
