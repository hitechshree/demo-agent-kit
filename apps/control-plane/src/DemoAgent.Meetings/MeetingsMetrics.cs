using System.Diagnostics.Metrics;
using DemoAgent.Meetings.Domain;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Telemetry;

namespace DemoAgent.Meetings;

/// <summary>
/// Metrics on meter <c>DemoAgent.Meetings</c> for dashboard 5 and the meeting alerts (07-infra-config.md section 4,
/// ADR 0040): <c>meeting_joins_total</c> (outcome joined or failed: the provider accepted or refused the bot),
/// <c>meeting_bot_states_total</c> (every state a bot entered, by platform), <c>meeting_time_to_admit_ms</c>
/// (joining or waiting room to in call, <c>lobby</c> true when the bot waited in the lobby) and
/// <c>meeting_waiting_room_timeouts_total</c>. Labels are fixed vocabularies (platform, state), never ids or URLs.
/// </summary>
public sealed class MeetingsMetrics : IDisposable
{
    public const string MeterName = "DemoAgent.Meetings";
    private const double MaxAdmitMs = 6 * 60 * 60 * 1000;

    private readonly Meter _meter;
    private readonly Counter<long> _joins;
    private readonly Counter<long> _states;
    private readonly Histogram<double> _timeToAdmit;
    private readonly Counter<long> _waitingRoomTimeouts;

    public MeetingsMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        _meter = meters.Create(MeterName);
        _joins = _meter.CreateCounter<long>("meeting_joins_total", description: "Meeting bot join attempts by outcome");
        _states = _meter.CreateCounter<long>("meeting_bot_states_total", description: "Meeting bot state changes by new state and platform");
        _timeToAdmit = _meter.CreateHistogram("meeting_time_to_admit_ms", "ms", "Joining or waiting room to in call",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = AdmitBuckets });
        _waitingRoomTimeouts = _meter.CreateCounter<long>("meeting_waiting_room_timeouts_total",
            description: "Bots that left the waiting room after WAITING_ROOM_TIMEOUT_MIN");
    }

    /// <summary>Seconds-scale buckets (as ms): admission is a human action, from a few seconds to the 10-minute timeout.</summary>
    public static IReadOnlyList<double> AdmitBuckets { get; } =
        [1_000, 2_000, 5_000, 10_000, 20_000, 30_000, 60_000, 120_000, 300_000, 600_000, 1_200_000];

    public void JoinAttempted(bool joined) => _joins.Add(1, Tag("outcome", joined ? "joined" : "failed"));

    public void Moved(string platform, MeetingBotState from, MeetingBotState to, TimeSpan inPreviousState)
    {
        var platformTag = Tag("platform", Platform(platform));
        _states.Add(1, Tag("state", MeetingBotStates.ToWire(to)), platformTag);
        if (to == MeetingBotState.In_call && from is MeetingBotState.Joining or MeetingBotState.Waiting_room)
        {
            _timeToAdmit.Record(Math.Clamp(inPreviousState.TotalMilliseconds, 0, MaxAdmitMs), platformTag,
                Tag("lobby", from == MeetingBotState.Waiting_room ? "true" : "false"));
        }
    }

    public void WaitingRoomTimedOut(string platform) => _waitingRoomTimeouts.Add(1, Tag("platform", Platform(platform)));

    private static string Platform(string? platform) => platform switch
    {
        MeetingPlatforms.Zoom or MeetingPlatforms.Teams or MeetingPlatforms.Meet => platform,
        _ => "other",
    };

    private static KeyValuePair<string, object?> Tag(string key, string value) => new(key, value);

    public void Dispose() => _meter.Dispose();
}
