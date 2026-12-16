namespace DemoAgent.Meetings.Transport;

/// <summary>
/// The meeting provider as the control plane sees it (CLAUDE.md stack: Recall.ai Output Media). Implementations never
/// log or put the meeting URL into exception messages (hard rule 12). The worker side has its own transport (ADR 0004).
/// </summary>
public interface IMeetingTransport
{
    /// <summary>Stored in <c>meeting_bots.provider</c>; webhooks are matched on it.</summary>
    string ProviderName { get; }

    /// <summary>Sends a bot to the meeting now; returns the provider's bot id.</summary>
    Task<string> CreateBotAsync(BotJoinRequest request, CancellationToken ct);

    /// <summary>Removes the bot from the call. Leaving a bot that already left is not an error.</summary>
    Task LeaveAsync(string providerBotId, CancellationToken ct);
}

/// <summary>What a provider bot needs to join: the stage page is what it shows as its camera/screen.</summary>
public sealed record BotJoinRequest(Guid MeetingBotId, string MeetingUrl, string BotName, Uri StageUrl, bool Recording)
{
    /// <summary>Never prints the meeting URL.</summary>
    public override string ToString() => $"BotJoinRequest {{ MeetingBotId = {MeetingBotId}, BotName = {BotName} }}";
}

/// <summary>A provider call failed. The message carries the status only, never the request.</summary>
public sealed class MeetingTransportException : Exception
{
    public MeetingTransportException()
    {
    }

    public MeetingTransportException(string message)
        : base(message)
    {
    }

    public MeetingTransportException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
