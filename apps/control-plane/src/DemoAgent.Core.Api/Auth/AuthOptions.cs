namespace DemoAgent.Core.Api.Auth;

/// <summary>OIDC settings (07-infra-config.md). Admin console tokens come from this issuer.</summary>
public sealed class AuthOptions
{
    [Microsoft.Extensions.Configuration.ConfigurationKeyName("OIDC_AUTHORITY")]
    public string Authority { get; set; } = string.Empty;

    [Microsoft.Extensions.Configuration.ConfigurationKeyName("OIDC_AUDIENCE")]
    public string Audience { get; set; } = string.Empty;
}
