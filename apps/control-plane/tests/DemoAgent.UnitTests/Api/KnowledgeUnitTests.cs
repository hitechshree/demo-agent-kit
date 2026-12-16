using System.Net;
using DemoAgent.Core.Api.Api;
using DemoAgent.Core.Api.Knowledge;
using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;

namespace DemoAgent.UnitTests.Api;

public sealed class KnowledgeUnitTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Publisher(Func<bool> outcome) : IMessagePublisher
    {
        public List<(string Exchange, string Key, object Message, bool Mandatory)> Sent { get; } = [];

        public Task<bool> PublishAsync<T>(string exchange, string routingKey, T message, bool mandatory, TimeSpan? expiration,
            CancellationToken ct)
        {
            Sent.Add((exchange, routingKey, message!, mandatory));
            return Task.FromResult(outcome());
        }
    }

    [Fact]
    public async Task Ingest_queue_publishes_a_mandatory_contract_message()
    {
        var publisher = new Publisher(() => true);
        var clock = new FixedClock(DateTimeOffset.Parse("2026-12-15T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var tenant = Guid.CreateVersion7();
        var source = Guid.CreateVersion7();

        await new RabbitMqIngestionQueue(publisher, clock).EnqueueAsync(tenant, source, default);

        var (exchange, key, message, mandatory) = Assert.Single(publisher.Sent);
        Assert.Equal(string.Empty, exchange);
        Assert.Equal(KnowledgeQueues.Ingest, key);
        Assert.True(mandatory);
        var ingest = Assert.IsType<IngestKnowledgeSource>(message);
        Assert.Equal((tenant, source, source, 1), (ingest.TenantId, ingest.SourceId, ingest.CorrelationId!.Value, ingest.SchemaVersion));
        Assert.Equal(clock.GetUtcNow(), ingest.SentAt);
    }

    [Fact]
    public async Task Ingest_queue_maps_broker_problems_to_503()
    {
        var unroutable = new RabbitMqIngestionQueue(new Publisher(() => false), TimeProvider.System);
        var down = new RabbitMqIngestionQueue(new Publisher(() => throw new IOException("broker down")), TimeProvider.System);

        Assert.Equal(503, (await Assert.ThrowsAsync<ApiException>(() => unroutable.EnqueueAsync(Guid.NewGuid(), Guid.NewGuid(), default))).Status);
        Assert.Equal(503, (await Assert.ThrowsAsync<ApiException>(() => down.EnqueueAsync(Guid.NewGuid(), Guid.NewGuid(), default))).Status);
    }

    [Theory]
    [InlineData(0.9, 0.0, 0.63)]
    [InlineData(0.5, 1.0, 0.65)]
    [InlineData(2.0, 2.0, 1.0)]
    [InlineData(-3.0, -1.0, -0.7)]
    public void Ranking_mixes_vector_and_term_similarity(double vector, double term, double expected) =>
        Assert.Equal(expected, KnowledgeRanking.Score(vector, term), 6);

    [Theory]
    [InlineData(1, 20)]
    [InlineData(8, 32)]
    public void Candidate_pool_grows_with_top_k(int topK, int pool) => Assert.Equal(pool, KnowledgeRanking.PoolSize(topK));

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("64:ff9b::a9fe:a9fe", false)]
    [InlineData("2002:a9fe:a9fe::1", false)]
    [InlineData("2001:0:4136:e378::1", false)]
    [InlineData("::a9fe:a9fe", false)]
    [InlineData("192.0.2.10", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("198.51.100.1", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("192.0.0.170", false)]
    [InlineData("2606:4700::1111", true)]
    public void Resolved_addresses_are_checked(string address, bool expected) =>
        Assert.Equal(expected, UrlPolicy.IsPublicAddress(IPAddress.Parse(address)));
}
