namespace DemoAgent.Integrations.Data;

/// <summary>The outcome of one delivery attempt, written back to the delivery log.</summary>
/// <param name="Status">pending (retry at <paramref name="NextAttemptAt"/>), succeeded, failed or skipped.</param>
public sealed record DeliveryResult(
    string Status, int Attempts, DateTimeOffset? NextAttemptAt, int? StatusCode, string? Error, string? ExternalId,
    DateTimeOffset At)
{
    public const string Pending = "pending";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Skipped = "skipped";

    /// <summary>Delivery log errors are short and never contain response bodies (which may echo personal data).</summary>
    public const int MaxErrorLength = 300;

    public static string? Trim(string? error) =>
        error is null ? null : error.Length <= MaxErrorLength ? error : error[..MaxErrorLength];
}
