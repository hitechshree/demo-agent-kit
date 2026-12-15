using DemoAgent.Shared.Contracts;

namespace DemoAgent.Meetings.Domain;

/// <summary>
/// scheduled -> joining -> waiting_room -> in_call -> left | failed (task 2.1). A bot may skip the waiting room, and
/// may leave or fail from any open state; left and failed are final.
/// </summary>
public static class MeetingBotStateMachine
{
    private static readonly Dictionary<MeetingBotState, MeetingBotState[]> Allowed = new()
    {
        [MeetingBotState.Scheduled] = [MeetingBotState.Joining, MeetingBotState.Left, MeetingBotState.Failed],
        [MeetingBotState.Joining] =
            [MeetingBotState.Waiting_room, MeetingBotState.In_call, MeetingBotState.Left, MeetingBotState.Failed],
        [MeetingBotState.Waiting_room] = [MeetingBotState.In_call, MeetingBotState.Left, MeetingBotState.Failed],
        [MeetingBotState.In_call] = [MeetingBotState.Left, MeetingBotState.Failed],
        [MeetingBotState.Left] = [],
        [MeetingBotState.Failed] = [],
    };

    public static bool CanMove(MeetingBotState from, MeetingBotState to) => Allowed[from].Contains(to);

    public static bool IsFinal(MeetingBotState state) => state is MeetingBotState.Left or MeetingBotState.Failed;
}
