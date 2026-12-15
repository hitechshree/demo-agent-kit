using DemoAgent.Shared.Hosting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DemoAgent.Shared.Auth;

/// <summary>
/// JWT bearer validation against the OIDC issuer (OIDC_AUTHORITY, OIDC_AUDIENCE), shared by the Gateway and the
/// services behind it: asymmetric signatures only, HTTPS metadata outside local/dev/test, raw claim names.
/// </summary>
public static class JwtSetup
{
    public const string TenantClaim = "tenant_id";
    public const string RoleClaim = "role";
    public const string SubjectClaim = "sub";

    /// <summary>IdP signing algorithms accepted; symmetric and <c>none</c> tokens are rejected.</summary>
    public static readonly string[] AsymmetricAlgorithms = ["RS256", "RS384", "RS512", "PS256", "ES256", "ES384"];

    public static IServiceCollection AddDemoAgentJwt(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var authority = configuration["OIDC_AUTHORITY"];
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(jwt =>
        {
            jwt.Authority = string.IsNullOrWhiteSpace(authority) ? null : authority;
            jwt.Audience = configuration["OIDC_AUDIENCE"];
            jwt.RequireHttpsMetadata = !DeploymentEnvironment.IsDevelopmentLike(configuration);
            jwt.MapInboundClaims = false;
            jwt.TokenValidationParameters.ValidAlgorithms = AsymmetricAlgorithms;
            jwt.TokenValidationParameters.NameClaimType = SubjectClaim;
            jwt.TokenValidationParameters.RoleClaimType = RoleClaim;
            jwt.TokenValidationParameters.ValidateAudience = true;
        });
        return services;
    }
}
