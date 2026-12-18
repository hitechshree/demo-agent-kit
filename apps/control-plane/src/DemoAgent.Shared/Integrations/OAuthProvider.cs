namespace DemoAgent.Shared.Integrations;

/// <summary>
/// A CRM's OAuth 2.0 authorization-code endpoints (vendors' public docs; ADR 0026). <see cref="UsesPkce"/> sends an
/// S256 code challenge; every flow also has a single-use state.
/// </summary>
public sealed record OAuthProvider(
    string Type, Uri AuthorizeEndpoint, Uri TokenEndpoint, string Scopes, char ScopeSeparator, bool UsesPkce,
    IReadOnlyDictionary<string, string> ExtraAuthorizeParameters);
