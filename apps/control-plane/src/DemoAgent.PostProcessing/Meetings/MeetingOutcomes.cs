using DemoAgent.Shared.Contracts;

namespace DemoAgent.PostProcessing.Meetings;

/// <summary>
/// How a meeting ended for the agent (brief.json <c>meeting.outcome</c>, ADR 0035), from the bot row and the
/// session's end reason. Leave reasons are ours (<c>waiting_room_timeout</c>, <c>cancelled</c>, ...) or the provider's
/// webhook <c>sub_code</c> (Recall.ai: <c>timeout_exceeded_waiting_room</c>, <c>bot_kicked_from_call</c>, ...).
/// </summary>
public static class MeetingOutcomes
{
    public const string Completed = "completed";
    public const string WaitingRoomTimeout = "waiting_room_timeout";
    public const string RemovedByHost = "removed_by_host";
    public const string NotAdmitted = "not_admitted";
    public const string BotFailed = "bot_failed";

    /// <summary>A scheduled bot the requester cancelled: no meeting took place, so no brief is written.</summary>
    public const string CancelledReason = "cancelled";

    private static readonly HashSet<string> WaitingRoomReasons = new(StringComparer.Ordinal)
    {
        "waiting_room_timeout", "timeout_exceeded_waiting_room",
    };

    private static readonly HashSet<string> RemovedReasons = new(StringComparer.Ordinal)
    {
        "bot_kicked_from_call", "bot_kicked_from_waiting_room", "removed_by_host", "removed_from_meeting",
    };

    public static string Classify(MeetingFacts facts, EndReason? endReason)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var reason = facts.LeaveReason ?? "";
        if (WaitingRoomReasons.Contains(reason))
        {
            return WaitingRoomTimeout;
        }

        if (RemovedReasons.Contains(reason) || endReason == EndReason.Removed_from_meeting)
        {
            return RemovedByHost;
        }

        if (facts.Status == "failed")
        {
            return BotFailed;
        }

        return facts.AdmittedAt is null && facts.Status is not null ? NotAdmitted : Completed;
    }

    /// <summary>The session end reason to use when no worker ever ran the session (synthesised SessionCompleted).</summary>
    public static EndReason EndReasonFor(string outcome) => outcome switch
    {
        RemovedByHost => EndReason.Removed_from_meeting,
        BotFailed => EndReason.Worker_error,
        _ => EndReason.Meeting_ended,
    };
}
