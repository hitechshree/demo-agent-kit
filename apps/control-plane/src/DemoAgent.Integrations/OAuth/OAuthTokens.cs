namespace DemoAgent.Integrations.OAuth;

/// <summary>A token response. Values are secrets: they go to <c>ISecretStore</c> only, never to logs or the database.</summary>
public sealed record OAuthTokens(string AccessToken, string? RefreshToken, int? ExpiresInSeconds, string? InstanceUrl, string? ApiDomain);
