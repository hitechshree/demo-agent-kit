using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;

namespace DemoAgent.Meetings.Messaging;

/// <summary>Publishes meeting messages through <see cref="IMessagePublisher"/> (ADR 0014).</summary>
public sealed class RabbitMqMeetingEvents(IMessagePublisher publisher) : IMeetingEvents
{
    public const string Exchange = "demo.sessions";
    public const string StateRoutingKey = "meeting.state";

    /// <summary>A command older than this is useless to the worker (hard rule 10: obey within 1 s).</summary>
    public static readonly TimeSpan CommandTtl = TimeSpan.FromSeconds(30);

    public static string CommandRoutingKey(Guid sessionId) => "meeting.command." + sessionId.ToString();

    public Task PublishStateAsync(MeetingBotStateChanged change, CancellationToken ct) =>
        publisher.PublishAsync(Exchange, StateRoutingKey, change, mandatory: false, expiration: null, ct);

    public Task SendCommandAsync(Guid sessionId, MeetingCommand command, CancellationToken ct) =>
        publisher.PublishAsync(Exchange, CommandRoutingKey(sessionId), command, mandatory: false, CommandTtl, ct);
}
