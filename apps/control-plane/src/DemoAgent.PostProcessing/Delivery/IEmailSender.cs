namespace DemoAgent.PostProcessing.Delivery;

/// <summary>Sends email (hard rule 11: SMTP adapter, Mailpit locally; a fake in tests).</summary>
public interface IEmailSender
{
    /// <summary>False when email is not configured (no SMTP_URL); throws when sending failed.</summary>
    bool Enabled { get; }

    Task SendAsync(EmailMessage message, CancellationToken ct);
}
