extern alias orchestrator;

using System.Net;
using System.Net.Http.Headers;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Jobs;
using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using orchestrator::DemoAgent.Orchestrator.Api;
using orchestrator::DemoAgent.Orchestrator.Explore;
using orchestrator::DemoAgent.Orchestrator.Pool;
using orchestrator::DemoAgent.Orchestrator.Sessions;
using OrchestratorProgram = orchestrator::Program;

namespace DemoAgent.UnitTests.Orchestrator;

internal sealed class FakeExplorePool : IExplorePool
{
    public Queue<string> Ready { get; } = new();

    public List<string> Regions { get; } = [];

    public Task<string?> TakeReadyAsync(string region, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Regions.Add(region);
        return Task.FromResult(Ready.TryDequeue(out var id) ? id : null);
    }
}

/// <summary>ADR 0043: explore jobs through the Orchestrator's internal API, called by Core.Api's explore client.</summary>
public sealed class ExploreAssignmentApiTests : IAsyncLifetime
{
    private const string Token = "orchestrator-api-token-for-tests-000000000001";
    private const string SigningKey = "worker-signing-key-worker-signing-key-000000001";
    private readonly FakeExplorePool _pool = new();
    private readonly FakePublisher _publisher = new();
    private WebApplicationFactory<OrchestratorProgram>? _factory;

    private WebApplicationFactory<OrchestratorProgram> Factory => _factory ?? throw new InvalidOperationException("Not initialised.");

    public Task InitializeAsync()
    {
        _factory = new WebApplicationFactory<OrchestratorProgram>().WithWebHostBuilder(web =>
        {
            web.UseEnvironment("Development");
            foreach (var (key, value) in new Dictionary<string, string>
            {
                ["DEPLOYMENT_ENV"] = "test", ["REDIS_URL"] = "redis://127.0.0.1:1/0", ["RABBITMQ_URL"] = "amqp://u:p@127.0.0.1:1/",
                ["POSTGRES_OPS_CONNECTION"] = "Host=127.0.0.1;Port=1;Database=x;Username=x;Password=x",
                ["LIVEKIT_API_KEY"] = "APIkey", ["LIVEKIT_API_SECRET"] = "livekit-secret-livekit-secret-livekit-secret-0001",
                ["WORKER_TOKEN_SIGNING_KEY"] = SigningKey, ["ORCHESTRATOR_API_TOKEN"] = Token,
                ["LIVEKIT_PUBLIC_URL"] = "wss://lk.example", ["ASSIGN_TIMEOUT_MS"] = "200",
            })
            {
                web.UseSetting(key, value);
            }

            web.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton<IWorkerPool>(new FakePool());
                services.AddSingleton<IExplorePool>(_pool);
                services.AddSingleton<IMessagePublisher>(_publisher);
                services.AddSingleton<ISessionStore>(new FakeSessionStore());
            });
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    private OrchestratorExploreClient Client(string token = Token) => new(Factory.CreateClient(), token);

    private static Job NewJob(string kind = JobStatuses.KindExplore) =>
        new() { Id = Guid.CreateVersion7(), TenantId = Guid.CreateVersion7(), AppId = Guid.CreateVersion7(), Kind = kind };

    [Fact]
    public async Task A_ready_explore_worker_gets_the_job_with_a_job_scoped_token()
    {
        _pool.Ready.Enqueue("x-1");
        var job = NewJob(JobStatuses.KindPlaybookReplay);

        Assert.Equal("x-1", await Client().AssignAsync(job, "in", default));

        var sent = Assert.Single(_publisher.Sent);
        Assert.Equal((string.Empty, "worker.x-1", true), (sent.Exchange, sent.RoutingKey, sent.Mandatory));
        Assert.Equal(ExploreAssignmentService.MessageExpiry, sent.Expiration);
        var message = Assert.IsType<AssignExplore>(sent.Message);
        Assert.Equal((job.Id, job.TenantId, job.AppId, AssignExploreKind.Playbook_replay), (message.JobId, message.TenantId, message.AppId, message.Kind));
        Assert.Equal(job.Id, message.CorrelationId);
        Assert.Equal(["in"], _pool.Regions.Distinct());

        var validated = await new JsonWebTokenHandler().ValidateTokenAsync(message.WorkerToken, WorkerTokens.Validation(SigningKey));
        Assert.True(validated.IsValid);
        Assert.Equal(WorkerTokens.ExploreScope, validated.Claims[WorkerTokens.ScopeClaim]);
        Assert.Equal(job.Id.ToString(), validated.Claims[WorkerTokens.JobClaim]);
        Assert.Equal(job.TenantId.ToString(), validated.Claims[WorkerTokens.TenantClaim]);
        Assert.False(validated.Claims.ContainsKey(WorkerTokens.SessionClaim)); // cannot read a session context
    }

    [Fact]
    public async Task A_worker_whose_queue_is_gone_is_skipped()
    {
        _pool.Ready.Enqueue("x-gone");
        _pool.Ready.Enqueue("x-2");
        _publisher.Unroutable.Add("worker.x-gone");
        Assert.Equal("x-2", await Client().AssignAsync(NewJob(), "in", default));
    }

    [Fact]
    public async Task No_ready_worker_or_an_unconfirmed_publish_leaves_the_job_queued()
    {
        Assert.Null(await Client().AssignAsync(NewJob(), "in", default));
        _pool.Ready.Enqueue("x-3");
        _publisher.Throw = true;
        Assert.Null(await Client().AssignAsync(NewJob(), "in", default));
        Assert.Empty(_pool.Ready); // the worker is not offered again
    }

    [Fact]
    public async Task Wrong_token_and_invalid_requests_are_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<HttpRequestException>(
            () => Client("wrong").AssignAsync(NewJob(), "in", default))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<HttpRequestException>(
            () => Client().AssignAsync(NewJob(), "eu", default))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<HttpRequestException>(
            () => Client().AssignAsync(NewJob("other"), "in", default))).StatusCode);
        using var http = Factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await http.PostAsync(ExploreAssignmentEndpoints.Path,
            new StringContent("""{"job_id":"00000000-0000-0000-0000-000000000000","region":"in"}""", null, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_publisher.Sent);
    }

    [Theory]
    [InlineData(null, "in", "explore", "A request body")]
    [InlineData("ok", "in", "explore", null)]
    public void Request_rules(string? body, string region, string kind, string? problem)
    {
        var request = body is null ? null : new ExploreAssignRequest(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), kind, region);
        var found = ExploreAssignRequest.Problem(request, "in");
        if (problem is null)
        {
            Assert.Null(found);
        }
        else
        {
            Assert.StartsWith(problem, found, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Explore_client_treats_an_unreachable_orchestrator_and_5xx_as_no_worker()
    {
        using var down = new HttpClient(new StubHandler(_ => throw new HttpRequestException("refused"))) { BaseAddress = new Uri("http://o.test") };
        Assert.Null(await new OrchestratorExploreClient(down, Token).AssignAsync(NewJob(), "in", default));
        using var failing = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)))
        {
            BaseAddress = new Uri("http://o.test"),
        };
        Assert.Null(await new OrchestratorExploreClient(failing, Token).AssignAsync(NewJob(), "in", default));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
