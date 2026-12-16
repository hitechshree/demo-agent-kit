namespace DemoAgent.PostProcessing.Delivery;

/// <summary>How many brief deliveries went out and how many failed, per channel.</summary>
public sealed record DeliveryOutcome(int EmailsSent, int EmailsFailed, int SlackSent, int SlackFailed);
