using System.Net;
using System.Net.Mail;
using System.Net.Mime;

namespace DemoAgent.PostProcessing.Delivery;

/// <summary>
/// <see cref="IEmailSender"/> over SMTP (<c>SMTP_URL</c>: <c>smtp://host:port</c>, or <c>smtps://user:pass@host:port</c>
/// for STARTTLS with credentials). Uses the framework's SmtpClient, which
/// is enough for Mailpit and a relay; a client per message, since SmtpClient is not thread-safe (ADR 0019).
/// </summary>
public sealed class SmtpEmailSender : IEmailSender
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly Uri? _server;
    private readonly MailAddress _from;

    public SmtpEmailSender(string? smtpUrl, string from)
    {
        _from = new MailAddress(from);
        if (string.IsNullOrWhiteSpace(smtpUrl))
        {
            return;
        }

        if (!Uri.TryCreate(smtpUrl, UriKind.Absolute, out var server) || server.Scheme is not ("smtp" or "smtps")
            || string.IsNullOrEmpty(server.Host))
        {
            throw new InvalidOperationException("SMTP_URL must look like smtp://host:port or smtps://user:pass@host:port.");
        }

        _server = server;
    }

    public bool Enabled => _server is not null;

    public async Task SendAsync(EmailMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        var server = _server ?? throw new InvalidOperationException("Email is not configured (SMTP_URL is empty).");
        using var mail = new MailMessage { From = _from, Subject = message.Subject, Body = message.Text, IsBodyHtml = false };
        foreach (var to in message.To)
        {
            mail.To.Add(to);
        }

        mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(message.Html, null, MediaTypeNames.Text.Html));
        using var client = new SmtpClient(server.Host, server.IsDefaultPort ? 25 : server.Port)
        {
            EnableSsl = server.Scheme == "smtps",
            Timeout = (int)Timeout.TotalMilliseconds,
            DeliveryMethod = SmtpDeliveryMethod.Network,
        };
        if (server.UserInfo is { Length: > 0 } userInfo)
        {
            var parts = userInfo.Split(':', 2);
            client.Credentials = new NetworkCredential(Uri.UnescapeDataString(parts[0]),
                parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
        }

        await client.SendMailAsync(mail, ct).ConfigureAwait(false);
    }
}
