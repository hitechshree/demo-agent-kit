namespace DemoAgent.Integrations.Webhooks;

/// <summary>The result of one POST: success on 2xx; anything else (including redirects) is a failure.</summary>
public sealed record WebhookAttempt(bool Success, int? StatusCode, string? Error);
