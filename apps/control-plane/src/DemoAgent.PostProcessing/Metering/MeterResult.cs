namespace DemoAgent.PostProcessing.Metering;

/// <summary>The outcome of metering a session; <see cref="Usage"/> is set when the session is metered (now or before).</summary>
public sealed record MeterResult(MeterOutcome Outcome, int BilledMinutes, UsageMonth? Usage)
{
    public static MeterResult NotFound { get; } = new(MeterOutcome.NotFound, 0, null);

    public static MeterResult NotEnded { get; } = new(MeterOutcome.NotEnded, 0, null);
}
