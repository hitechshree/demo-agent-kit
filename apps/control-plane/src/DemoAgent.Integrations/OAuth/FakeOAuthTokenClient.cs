using System.Collections.Concurrent;
using DemoAgent.Integrations.Crm;
using DemoAgent.Shared.Integrations;

namespace DemoAgent.Integrations.OAuth;

/// <summary>
/// Token endpoint fake (CRM_CONNECTORS=fake): accepts the code <see cref="FakeCode"/> only and returns made-up tokens
/// with the vendor-shaped instance URL / API domain, so the whole install flow runs locally without a vendor account.
/// </summary>
public sealed class FakeOAuthTokenClient : IOAuthTokenClient
{
    public const string FakeCode = "fake-code";
    private int _issued;

    public ConcurrentQueue<string> Calls { get; } = new();

    public Task<OAuthTokens> ExchangeCodeAsync(OAuthProvider provider, string code, Uri redirectUri, string codeVerifier,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Calls.Enqueue("exchange:" + provider.Type);
        if (code != FakeCode)
        {
            throw new CrmException(CrmFailure.Permanent, $"{provider.Type} exchange code: HTTP 400", 400);
        }

        return Task.FromResult(Issue(provider.Type));
    }

    public Task<OAuthTokens> RefreshAsync(OAuthProvider provider, string refreshToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Calls.Enqueue("refresh:" + provider.Type);
        return Task.FromResult(Issue(provider.Type) with { RefreshToken = null });
    }

    private OAuthTokens Issue(string type)
    {
        var n = Interlocked.Increment(ref _issued);
        return new OAuthTokens($"fake-access-{type}-{n}", $"fake-refresh-{type}", 1800,
            type == OAuthProviders.Salesforce ? "https://fake-dev-ed.my.salesforce.com" : null,
            type == OAuthProviders.Zoho ? "https://www.zohoapis.com" : null);
    }
}
