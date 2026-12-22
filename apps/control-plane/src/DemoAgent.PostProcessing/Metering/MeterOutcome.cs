namespace DemoAgent.PostProcessing.Metering;

/// <summary>What metering one session did.</summary>
public enum MeterOutcome
{
    /// <summary>The session was added to core.usage_monthly now.</summary>
    Metered,

    /// <summary>The session had been added before (redelivered SessionCompleted); nothing changed.</summary>
    AlreadyMetered,

    /// <summary>The session has not been recorded as ended yet (the Orchestrator has not handled SessionCompleted).</summary>
    NotEnded,

    /// <summary>The message's tenant has no such session (RLS).</summary>
    NotFound,
}
