using DemoAgent.Shared.Integrations;

namespace DemoAgent.Integrations.OAuth;

/// <summary>The OAuth token endpoint of a CRM (hard rule 11: <see cref="FakeOAuthTokenClient"/> for local runs and tests).</summary>
public interface IOAuthTokenClient
{
    Task<OAuthTokens> ExchangeCodeAsync(OAuthProvider provider, string code, Uri redirectUri, string codeVerifier, CancellationToken ct);

    Task<OAuthTokens> RefreshAsync(OAuthProvider provider, string refreshToken, CancellationToken ct);
}
