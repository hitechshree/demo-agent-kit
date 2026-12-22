namespace DemoAgent.Integrations.Webhooks;

/// <summary>Webhook retries: 1 min, 5 min, 30 min, 2 h, 6 h after failed attempts 1-5, then failed (03-api.md section 5).</summary>
public static class RetrySchedule
{
    public static readonly IReadOnlyList<TimeSpan> Delays =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(6),
    ];

    /// <summary>Attempts in all (first try + retries).</summary>
    public static int MaxAttempts => Delays.Count + 1;

    /// <summary>When to try again after <paramref name="attemptsMade"/> failed attempts, or null to give up.</summary>
    public static DateTimeOffset? Next(int attemptsMade, DateTimeOffset now) =>
        attemptsMade >= 1 && attemptsMade <= Delays.Count ? now + Delays[attemptsMade - 1] : null;
}
