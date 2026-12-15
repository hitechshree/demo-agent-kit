using Microsoft.Extensions.Configuration;

namespace DemoAgent.Shared.Hosting;

/// <summary>
/// The deployment environment (<c>ENVIRONMENT</c> in .env). ASP.NET Core maps <c>ASPNETCORE_ENVIRONMENT</c> onto the
/// <c>ENVIRONMENT</c> configuration key, so services copy the raw variable to <see cref="Key"/> at startup.
/// Development conveniences (plaintext file secret store, in-memory rate limits, private target URLs, http OIDC
/// metadata) are allowed only in local, dev and test; an unset environment counts as production.
/// </summary>
public static class DeploymentEnvironment
{
    public const string Key = "DEPLOYMENT_ENVIRONMENT";

    private static readonly string[] DevelopmentLike = ["local", "dev", "test"];

    public static bool IsDevelopmentLike(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return DevelopmentLike.Contains(configuration[Key], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Copies the process's <c>ENVIRONMENT</c> variable to <see cref="Key"/> when it is set.</summary>
    public static void AddDeploymentEnvironment(this IConfigurationBuilder configuration)
    {
        if (Environment.GetEnvironmentVariable("ENVIRONMENT") is { Length: > 0 } deployment)
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { [Key] = deployment });
        }
    }
}
