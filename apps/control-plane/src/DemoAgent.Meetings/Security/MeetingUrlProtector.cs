using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace DemoAgent.Meetings.Security;

/// <summary>
/// Encrypts meeting URLs for <c>meeting_bots.meeting_url_enc</c> with ASP.NET Data Protection (AES-256-GCM, keys in the
/// secret store; ADR 0024). The plaintext URL exists only in memory while a bot is created or sent to the provider.
/// </summary>
public sealed class MeetingUrlProtector(IDataProtectionProvider provider)
{
    public const string Purpose = "DemoAgent.Meetings.MeetingUrl.v1";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public byte[] Protect(string meetingUrl)
    {
        ArgumentException.ThrowIfNullOrEmpty(meetingUrl);
        return _protector.Protect(Encoding.UTF8.GetBytes(meetingUrl));
    }

    public string Unprotect(byte[] protectedUrl)
    {
        ArgumentNullException.ThrowIfNull(protectedUrl);
        return Encoding.UTF8.GetString(_protector.Unprotect(protectedUrl));
    }
}
