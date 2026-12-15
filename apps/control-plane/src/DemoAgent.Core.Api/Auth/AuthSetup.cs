using DemoAgent.Core.Api.Api;
using DemoAgent.Shared.Tenancy;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace DemoAgent.Core.Api.Auth;

/// <summary>
/// JWT bearer authentication against the OIDC issuer and one policy per admin role. The tenant comes only from the
/// validated <c>tenant_id</c> claim (hard rule 7); a token without one is rejected.
/// </summary>
public static class AuthSetup
{
    public const string TenantClaim = "tenant_id";
    public const string RoleClaim = "role";

    /// <summary>IdP signing algorithms accepted; symmetric and <c>none</c> tokens are rejected.</summary>
    public static readonly string[] AsymmetricAlgorithms = ["RS256", "RS384", "RS512", "PS256", "ES256", "ES384"];

    public static IServiceCollection AddDemoAgentAuth(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.Get<AuthOptions>() ?? new AuthOptions();
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(jwt =>
        {
            jwt.Authority = string.IsNullOrWhiteSpace(options.Authority) ? null : options.Authority;
            jwt.Audience = options.Audience;
            jwt.RequireHttpsMetadata = !DeploymentEnvironment.IsDevelopmentLike(configuration);
            jwt.TokenValidationParameters.ValidAlgorithms = AsymmetricAlgorithms;
            jwt.MapInboundClaims = false;
            jwt.TokenValidationParameters.NameClaimType = "sub";
            jwt.TokenValidationParameters.RoleClaimType = RoleClaim;
            jwt.TokenValidationParameters.ValidateAudience = true;
        });
        services.AddAuthorizationBuilder()
            .AddPolicy(Roles.Viewer, p => p.RequireRole(Roles.AtLeast(Roles.Viewer)))
            .AddPolicy(Roles.Editor, p => p.RequireRole(Roles.AtLeast(Roles.Editor)))
            .AddPolicy(Roles.Admin, p => p.RequireRole(Roles.AtLeast(Roles.Admin)))
            .AddPolicy(Roles.Owner, p => p.RequireRole(Roles.AtLeast(Roles.Owner)));
        return services;
    }

    /// <summary>After authentication: put the token's tenant into the scope's <see cref="TenantContext"/>.</summary>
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
            }

            await next(context).ConfigureAwait(false);
        });
        return app;
    }
}
