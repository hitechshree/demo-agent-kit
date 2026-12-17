using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;

namespace DemoAgent.Meetings.Domain;

/// <summary>Wire names of <see cref="MeetingBotState"/> (the <c>status</c> column and API values).</summary>
public static class MeetingBotStates
{
    private static readonly Dictionary<string, MeetingBotState> ByWire =
        Enum.GetValues<MeetingBotState>().ToDictionary(ContractEnums.Wire, s => s, StringComparer.Ordinal);

    public static string ToWire(MeetingBotState state) => ContractEnums.Wire(state);

    public static MeetingBotState FromWire(string wire) =>
        ByWire.TryGetValue(wire, out var state) ? state : throw new FormatException("Unknown meeting bot state.");
}
