using System.Collections.Concurrent;

namespace DemoAgent.Meetings.Transport;

/// <summary>
/// Keyless transport (RECALL_API_KEY empty, hard rule 11): no bot joins anything. Calls are kept in memory so tests
/// can check them; state changes are driven by tests or by signed webhooks with provider <c>fake</c>.
/// </summary>
public sealed class FakeMeetingTransport : IMeetingTransport
{
    public const string Name = "fake";

    private readonly ConcurrentQueue<BotJoinRequest> _joins = new();
    private readonly ConcurrentQueue<string> _leaves = new();

    public string ProviderName => Name;

    /// <summary>When set, the next joins fail with this exception (tests of provider errors).</summary>
    public Exception? FailJoinsWith { get; set; }

    public IReadOnlyCollection<BotJoinRequest> Joins => _joins;

    public IReadOnlyCollection<string> Leaves => _leaves;

    public Task<string> CreateBotAsync(BotJoinRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (FailJoinsWith is { } failure)
        {
            return Task.FromException<string>(failure);
        }

        _joins.Enqueue(request);
        return Task.FromResult("fake-" + request.MeetingBotId.ToString("N"));
    }

    public Task LeaveAsync(string providerBotId, CancellationToken ct)
    {
        _leaves.Enqueue(providerBotId);
        return Task.CompletedTask;
    }
}
