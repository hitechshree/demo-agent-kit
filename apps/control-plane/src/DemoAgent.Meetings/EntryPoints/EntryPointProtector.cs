using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace DemoAgent.Meetings.EntryPoints;

/// <summary>
/// Data Protection (same key ring as meeting URLs, ADR 0024) for the entry points' own secrets: Slack response URLs at
/// rest, and the short-lived OAuth <c>state</c> of a calendar connect (ADR 0034).
/// </summary>
public sealed class EntryPointProtector(IDataProtectionProvider provider)
{
    public const string ResponseUrlPurpose = "DemoAgent.Meetings.SlackResponseUrl.v1";
    public const string OAuthStatePurpose = "DemoAgent.Meetings.CalendarOAuthState.v1";

    private readonly IDataProtector _responseUrls = provider.CreateProtector(ResponseUrlPurpose);
    private readonly ITimeLimitedDataProtector _states = provider.CreateProtector(OAuthStatePurpose).ToTimeLimitedDataProtector();

    public byte[] ProtectResponseUrl(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return _responseUrls.Protect(Encoding.UTF8.GetBytes(url.AbsoluteUri));
    }

    public Uri UnprotectResponseUrl(byte[] value) => new(Encoding.UTF8.GetString(_responseUrls.Unprotect(value)));

    public string ProtectState(string payload, TimeSpan lifetime) => _states.Protect(payload, lifetime);

    /// <summary>The payload, or null when the state was tampered with or has expired.</summary>
    public string? UnprotectState(string state)
    {
        try
        {
            return _states.Unprotect(state);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }
}
