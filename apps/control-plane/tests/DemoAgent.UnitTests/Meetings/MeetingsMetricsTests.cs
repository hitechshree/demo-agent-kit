extern alias meetings;

using System.Diagnostics.Metrics;
using DemoAgent.Shared.Contracts;
using meetings::DemoAgent.Meetings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace DemoAgent.UnitTests.Meetings;

/// <summary>Dashboard 5 metrics of the Meetings service (task 2.7, ADR 0040).</summary>
public sealed class MeetingsMetricsTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly MeetingsMetrics _metrics;

    public MeetingsMetricsTests() => _metrics = new MeetingsMetrics(Factory);

    private IMeterFactory Factory => _services.GetRequiredService<IMeterFactory>();

    public void Dispose()
    {
        _metrics.Dispose();
        _services.Dispose();
    }

    private MetricCollector<T> Collect<T>(string name) where T : struct => new(Factory, MeetingsMetrics.MeterName, name);

    [Fact]
    public void Joins_states_admission_time_and_lobby_timeouts_are_recorded()
    {
        using var joins = Collect<long>("meeting_joins_total");
        using var states = Collect<long>("meeting_bot_states_total");
        using var admit = Collect<double>("meeting_time_to_admit_ms");
        using var timeouts = Collect<long>("meeting_waiting_room_timeouts_total");

        _metrics.JoinAttempted(joined: true);
        _metrics.JoinAttempted(joined: false);
        _metrics.Moved("zoom", MeetingBotState.Joining, MeetingBotState.Waiting_room, TimeSpan.FromSeconds(4));
        _metrics.Moved("zoom", MeetingBotState.Waiting_room, MeetingBotState.In_call, TimeSpan.FromSeconds(42));
        _metrics.Moved("meet", MeetingBotState.Joining, MeetingBotState.In_call, TimeSpan.FromSeconds(3));
        _metrics.Moved("teams", MeetingBotState.In_call, MeetingBotState.Left, TimeSpan.FromMinutes(30));
        _metrics.Moved("evil.example", MeetingBotState.Scheduled, MeetingBotState.Joining, TimeSpan.FromDays(3));
        _metrics.Moved("zoom", MeetingBotState.Waiting_room, MeetingBotState.In_call, TimeSpan.FromDays(3));
        _metrics.WaitingRoomTimedOut("teams");

        Assert.Equal(["joined", "failed"], joins.GetMeasurementSnapshot().Select(m => m.Tags["outcome"]));
        Assert.Equal(["waiting_room:zoom", "in_call:zoom", "in_call:meet", "left:teams", "joining:other", "in_call:zoom"],
            states.GetMeasurementSnapshot().Select(m => $"{m.Tags["state"]}:{m.Tags["platform"]}"));
        Assert.Equal(["zoom:true:42000", "meet:false:3000", "zoom:true:21600000"],
            admit.GetMeasurementSnapshot().Select(m => $"{m.Tags["platform"]}:{m.Tags["lobby"]}:{m.Value}"));
        Assert.Equal("teams", Assert.Single(timeouts.GetMeasurementSnapshot()).Tags["platform"]);
    }
}
