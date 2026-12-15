using DemoAgent.Core.Api.Cli;

namespace DemoAgent.Core.Api.Api;

/// <summary>
/// The deployment environment (<c>ENVIRONMENT</c> in .env, read raw by Program). Development conveniences — the
/// plaintext file secret store, private target URLs, http OIDC metadata — are allowed only in local, dev and test;
/// an unset environment counts as production.
/// </summary>
public static class DeploymentEnvironment
{
    private static readonly string[] DevelopmentLike = ["local", "dev", "test"];

    public static bool IsDevelopmentLike(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return DevelopmentLike.Contains(configuration[DatabaseCommands.DeploymentEnvironmentKey], StringComparer.OrdinalIgnoreCase);
    }
}
