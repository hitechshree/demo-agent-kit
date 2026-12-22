using System.Net;
using DemoAgent.Shared.Email;
using DemoAgent.Shared.Security;

namespace DemoAgent.Core.Api.Users;

/// <summary>
/// Sends the invitation email through the shared <see cref="IEmailSender"/> (SMTP, Mailpit locally, a fake in tests).
/// No IdP call is made (ADR 0041): the invitee signs in with the IdP account for that email and the first
/// <c>GET /v1/users/me</c> binds the row to the token's subject. A failed or disabled send never fails the invitation;
/// the response says whether the email went out. Logs carry the masked address only (hard rule 12).
/// </summary>
public sealed partial class InvitationMailer(IEmailSender email, string consoleUrl, ILogger<InvitationMailer> logger)
{
    public async Task<bool> SendAsync(string to, string displayName, string tenantName, string role, CancellationToken ct)
    {
        var masked = PiiMask.Email(to);
        if (!email.Enabled)
        {
            LogSkipped(logger, masked);
            return false;
        }

        var link = consoleUrl.TrimEnd('/') + "/";
        var subject = $"You are invited to {tenantName} on Demo Agent";
        var text = $"Hello {displayName},\n\nYou have been invited to {tenantName} as {role}. Sign in at {link} with this email address.\n";
        var html = $"<p>Hello {WebUtility.HtmlEncode(displayName)},</p><p>You have been invited to {WebUtility.HtmlEncode(tenantName)} as "
            + $"{WebUtility.HtmlEncode(role)}. <a href=\"{WebUtility.HtmlEncode(link)}\">Sign in</a> with this email address.</p>";
        try
        {
            await email.SendAsync(new EmailMessage([to], subject, html, text), ct).ConfigureAwait(false);
            LogSent(logger, masked);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(logger, masked, ex.GetType().Name);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Invitation email to {Email} not sent: email is disabled (SMTP_URL empty)")]
    private static partial void LogSkipped(ILogger logger, string? email);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invitation email sent to {Email}")]
    private static partial void LogSent(ILogger logger, string? email);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Invitation email to {Email} failed ({Error})")]
    private static partial void LogFailed(ILogger logger, string? email, string error);
}
