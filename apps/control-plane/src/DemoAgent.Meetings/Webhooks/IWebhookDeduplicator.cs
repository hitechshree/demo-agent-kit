namespace DemoAgent.Meetings.Webhooks;

/// <summary>Idempotency on the provider event id for 24 h (03-api.md section 4.4).</summary>
public interface IWebhookDeduplicator
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>True the first time <paramref name="eventId"/> is seen within the window.</summary>
    Task<bool> TryBeginAsync(string eventId, CancellationToken ct);

    /// <summary>Forgets an event whose handling failed, so the provider's retry is processed.</summary>
    Task ForgetAsync(string eventId, CancellationToken ct);
}
