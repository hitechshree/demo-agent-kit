namespace DemoAgent.PostProcessing.Delivery;

/// <summary>Posts a message to a tenant's Slack incoming webhook (hard rule 11: HTTP adapter; a fake in tests).</summary>
public interface ISlackNotifier
{
    /// <summary>Throws <see cref="ArgumentException"/> for a webhook URL outside the allowed hosts, or on failure.</summary>
    Task PostAsync(string webhookUrl, string payloadJson, CancellationToken ct);
}
