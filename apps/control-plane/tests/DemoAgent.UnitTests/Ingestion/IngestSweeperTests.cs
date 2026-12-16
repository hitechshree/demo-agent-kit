extern alias ingestion;
using ingestion::DemoAgent.Ingestion.Data;
using ingestion::DemoAgent.Ingestion.Sweeping;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.UnitTests.Ingestion;

/// <summary>B-006 / ADR 0040: the stuck-ingestion sweep, with fakes for the finder, store and queue.</summary>
public sealed class IngestSweeperTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Finder(params StuckSource[] sources) : IStuckSourceFinder
    {
        public DateTimeOffset? AskedBefore { get; private set; }

        public int AskedLimit { get; private set; }

        public Task<IReadOnlyList<StuckSource>> FindAsync(DateTimeOffset stuckBefore, int limit, CancellationToken ct)
        {
            AskedBefore = stuckBefore;
            AskedLimit = limit;
            return Task.FromResult<IReadOnlyList<StuckSource>>(sources);
        }
    }

    private sealed class Store : IKnowledgeStore
    {
        public Dictionary<Guid, StuckOutcome> Outcomes { get; } = [];

        public HashSet<Guid> Throws { get; } = [];

        public List<(Guid Tenant, Guid Source, DateTimeOffset Since)> Restored { get; } = [];

        public string? LastError { get; private set; }

        public int? LastMax { get; private set; }

        public Task<StuckOutcome> ResetStuckAsync(Guid tenantId, Guid sourceId, DateTimeOffset stuckBefore, int maxRetries,
            string error, CancellationToken ct)
        {
            if (Throws.Contains(sourceId))
            {
                throw new InvalidOperationException("db down");
            }

            LastError = error;
            LastMax = maxRetries;
            return Task.FromResult(Outcomes.GetValueOrDefault(sourceId, StuckOutcome.Requeued));
        }

        public Task RestoreStuckAsync(Guid tenantId, Guid sourceId, DateTimeOffset stuckSince, CancellationToken ct)
        {
            Restored.Add((tenantId, sourceId, stuckSince));
            return Task.CompletedTask;
        }

        public Task<SourceRecord?> ClaimAsync(Guid tenantId, Guid sourceId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlySet<string>> ExistingHashesAsync(Guid tenantId, Guid sourceId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<int?> ReplaceAsync(Guid tenantId, Guid sourceId, IReadOnlyCollection<string> keep, IReadOnlyList<NewChunk> added,
            CancellationToken ct) => throw new NotSupportedException();

        public Task FailAsync(Guid tenantId, Guid sourceId, string error, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Queue : IIngestRequeue
    {
        public List<(Guid Tenant, Guid Source)> Sent { get; } = [];

        public Func<Guid, bool> Routes { get; set; } = _ => true;

        public Exception? Failure { get; set; }

        public Task<bool> EnqueueAsync(Guid tenantId, Guid sourceId, CancellationToken ct)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            Sent.Add((tenantId, sourceId));
            return Task.FromResult(Routes(sourceId));
        }
    }

    private sealed class Publisher : IMessagePublisher
    {
        public List<(string Exchange, string Key, object Message, bool Mandatory)> Published { get; } = [];

        public Task<bool> PublishAsync<T>(string exchange, string routingKey, T message, bool mandatory, TimeSpan? expiration,
            CancellationToken ct)
        {
            Published.Add((exchange, routingKey, message!, mandatory));
            return Task.FromResult(true);
        }
    }

    private static StuckSource Source() => new(Guid.CreateVersion7(), Guid.CreateVersion7());

    private static IngestSweeper Sweeper(Finder finder, Store store, Queue queue, IngestSweepOptions? options = null) =>
        new(finder, store, queue, options ?? new IngestSweepOptions(), new FixedClock(), NullLogger<IngestSweeper>.Instance);

    [Fact]
    public async Task Requeues_stuck_sources_and_marks_exhausted_ones_error()
    {
        var (requeue, exhausted, raced) = (Source(), Source(), Source());
        var store = new Store();
        store.Outcomes[exhausted.SourceId] = StuckOutcome.Failed;
        store.Outcomes[raced.SourceId] = StuckOutcome.Skipped;
        var finder = new Finder(requeue, exhausted, raced);
        var queue = new Queue();

        var result = await Sweeper(finder, store, queue, new IngestSweepOptions { MaxRetries = 2 }).RunAsync(default);

        Assert.Equal(new IngestSweepResult(1, 1, 1, 0), result);
        Assert.Equal(Now - TimeSpan.FromMinutes(30), finder.AskedBefore);
        Assert.Equal(100, finder.AskedLimit);
        Assert.Equal([(requeue.TenantId, requeue.SourceId)], queue.Sent);
        Assert.Equal(2, store.LastMax);
        Assert.Contains("3 times", store.LastError, StringComparison.Ordinal);
        Assert.Empty(store.Restored);
    }

    [Fact]
    public async Task A_failed_requeue_restores_the_source_for_the_next_sweep()
    {
        var (unrouted, broken) = (Source(), Source());
        var store = new Store();
        var queue = new Queue { Routes = id => id != unrouted.SourceId };
        var result = await Sweeper(new Finder(unrouted), store, queue).RunAsync(default);
        Assert.Equal(new IngestSweepResult(0, 0, 0, 1), result);

        queue.Failure = new InvalidOperationException("broker down");
        result = await Sweeper(new Finder(broken), store, queue).RunAsync(default);
        Assert.Equal(new IngestSweepResult(0, 0, 0, 1), result);

        var cutoff = Now - TimeSpan.FromMinutes(30);
        Assert.Equal([(unrouted.TenantId, unrouted.SourceId, cutoff), (broken.TenantId, broken.SourceId, cutoff)], store.Restored);
    }

    [Fact]
    public async Task One_failing_source_does_not_stop_the_sweep()
    {
        var (bad, good) = (Source(), Source());
        var store = new Store();
        store.Throws.Add(bad.SourceId);
        var queue = new Queue();
        var result = await Sweeper(new Finder(bad, good), store, queue).RunAsync(default);
        Assert.Equal(new IngestSweepResult(1, 0, 1, 0), result);
        Assert.Equal([(good.TenantId, good.SourceId)], queue.Sent);
    }

    [Fact]
    public async Task Nothing_stuck_is_a_quiet_sweep() =>
        Assert.Equal(new IngestSweepResult(0, 0, 0, 0), await Sweeper(new Finder(), new Store(), new Queue()).RunAsync(default));

    [Fact]
    public async Task Service_survives_a_failing_sweep_and_stops_on_cancel()
    {
        var store = new Store();
        var source = Source();
        store.Throws.Add(source.SourceId);
        var failingFinder = new ThrowingFinder();
        var sweeper = new IngestSweeper(failingFinder, store, new Queue(), new IngestSweepOptions(), new FixedClock(),
            NullLogger<IngestSweeper>.Instance);
        using var service = new IngestSweeperService(sweeper, new IngestSweepOptions(), TimeProvider.System,
            NullLogger<IngestSweeperService>.Instance);

        await service.SweepOnceAsync(default); // logged, not thrown
        Assert.Equal(1, failingFinder.Calls);
        await service.StartAsync(default);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (failingFinder.Calls < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        await service.StopAsync(default);
        Assert.True(failingFinder.Calls >= 2); // the loop's first sweep ran despite the earlier failure
        Assert.True(service.ExecuteTask!.IsCompleted);
    }

    private sealed class ThrowingFinder : IStuckSourceFinder
    {
        public int Calls { get; private set; }

        public Task<IReadOnlyList<StuckSource>> FindAsync(DateTimeOffset stuckBefore, int limit, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("db down");
        }
    }

    [Fact]
    public async Task Requeue_publishes_the_ingest_message_for_the_rows_tenant()
    {
        var publisher = new Publisher();
        var (tenant, source) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        Assert.True(await new RabbitMqIngestRequeue(publisher, new FixedClock()).EnqueueAsync(tenant, source, default));
        var sent = Assert.Single(publisher.Published);
        Assert.Equal((string.Empty, KnowledgeQueues.Ingest, true), (sent.Exchange, sent.Key, sent.Mandatory));
        var message = Assert.IsType<IngestKnowledgeSource>(sent.Message);
        Assert.Equal((tenant, source, Now), (message.TenantId, message.SourceId, message.SentAt));
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void Options_default_and_read_the_environment()
    {
        var defaults = IngestSweepOptions.FromConfiguration(Config(), TimeSpan.FromMinutes(20));
        Assert.Equal((TimeSpan.FromMinutes(30), 3, TimeSpan.FromMinutes(5)), (defaults.StuckTimeout, defaults.MaxRetries, defaults.Interval));

        var custom = IngestSweepOptions.FromConfiguration(
            Config(("INGEST_STUCK_TIMEOUT_MINUTES", "6"), ("INGEST_STUCK_MAX_RETRIES", "0")), TimeSpan.FromMinutes(5));
        Assert.Equal((TimeSpan.FromMinutes(6), 0, TimeSpan.FromMinutes(3)), (custom.StuckTimeout, custom.MaxRetries, custom.Interval));
    }

    [Theory]
    [InlineData("INGEST_STUCK_TIMEOUT_MINUTES", "20", "job cap")]
    [InlineData("INGEST_STUCK_TIMEOUT_MINUTES", "0", "INGEST_STUCK_TIMEOUT_MINUTES")]
    [InlineData("INGEST_STUCK_TIMEOUT_MINUTES", "abc", "INGEST_STUCK_TIMEOUT_MINUTES")]
    [InlineData("INGEST_STUCK_TIMEOUT_MINUTES", "1441", "INGEST_STUCK_TIMEOUT_MINUTES")]
    [InlineData("INGEST_STUCK_MAX_RETRIES", "-1", "INGEST_STUCK_MAX_RETRIES")]
    [InlineData("INGEST_STUCK_MAX_RETRIES", "21", "INGEST_STUCK_MAX_RETRIES")]
    public void Options_refuse_bad_values(string key, string value, string message)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            IngestSweepOptions.FromConfiguration(Config((key, value)), TimeSpan.FromMinutes(20)));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }
}
