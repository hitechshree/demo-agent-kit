extern alias orchestrator;

using System.Net;
using System.Net.Http.Headers;
using DemoAgent.Core.Api.Services;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using orchestrator::DemoAgent.Orchestrator.Api;
using orchestrator::DemoAgent.Orchestrator.Pool;
using orchestrator::DemoAgent.Orchestrator.Sessions;
using OrchestratorProgram = orchestrator::Program;
using OrchTestJob = orchestrator::DemoAgent.Orchestrator.Assignment.TestJobRequest;
using OrchTestJobService = orchestrator::DemoAgent.Orchestrator.Assignment.TestJobService;

namespace DemoAgent.UnitTests.Orchestrator;

/// <summary>The internal assignment API through the real pipeline, called by Core.Api's <see cref="OrchestratorClient"/>.</summary>
public sealed class AssignmentApiTests : IAsyncLifetime
{
    private const string Token = "orchestrator-api-token-for-tests-000000000001";
    private readonly FakePool _pool = new();
    private readonly FakePublisher _publisher = new();
    private readonly FakeEgressStore _egress = new();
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
                ["WORKER_TOKEN_SIGNING_KEY"] = "worker-signing-key-worker-signing-key-000000001", ["ORCHESTRATOR_API_TOKEN"] = Token,
                ["LIVEKIT_PUBLIC_URL"] = "wss://lk.example", ["ASSIGN_TIMEOUT_MS"] = "200",
            })
            {
                web.UseSetting(key, value);
            }

            web.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton<IWorkerPool>(_pool);
                services.AddSingleton<IMessagePublisher>(_publisher);
                services.AddSingleton<ISessionStore>(new FakeSessionStore());
                services.AddSingleton<DemoAgent.Shared.Egress.IEgressAllowlistStore>(_egress);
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

    private OrchestratorClient Client(string token = Token) => new(Factory.CreateClient(), token);

    private static WorkerRequest Request() => new(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "en", "link")
    {
        Region = "in", MapVersionId = Guid.CreateVersion7(), PersonaId = Guid.CreateVersion7(), MaxMinutes = 20,
        CredentialRef = "tenants/t/apps/a/login", Visitor = new WorkerVisitor(Guid.CreateVersion7(), "Ana", "ana@buyer.test", "Buyer"),
    };

    [Fact]
    public async Task Core_api_gets_an_assignment_and_the_worker_gets_the_session()
    {
        _pool.Ready.Enqueue("w-9");
        var request = Request();

        var assignment = await Client().AssignAsync(request, default);

        Assert.NotNull(assignment);
        Assert.Equal(("w-9", "wss://lk.example"), (assignment.WorkerId, assignment.LiveKitUrl));
        Assert.False(string.IsNullOrEmpty(assignment.VisitorToken));
        var message = Assert.IsType<AssignSession>(Assert.Single(_publisher.Sent).Message);
        Assert.Equal((request.SessionId, request.TenantId, SessionChannel.Link), (message.SessionId, message.TenantId, message.Channel));
        Assert.Equal((request.MapVersionId, request.PersonaId, 20), (message.MapVersionId, message.PersonaId, message.Limits.MaxMinutes));
        Assert.Equal(("Ana", "ana@buyer.test", "Buyer"), (message.Visitor.Name, message.Visitor.Email, message.Visitor.Company));
    }

    [Fact]
    public async Task The_app_allowlist_travels_to_the_egress_grant()
    {
        _pool.Ready.Enqueue("w-8");
        var request = Request() with { UrlAllowlist = ["https://app.acme.test/**", "https://*.cdn.acme.test/**"] };

        Assert.NotNull(await Client().AssignAsync(request, default));

        var message = Assert.IsType<AssignSession>(Assert.Single(_publisher.Sent).Message);
        Assert.NotNull(message.EgressProxyToken);
        Assert.Equal(request.UrlAllowlist, _egress.Sessions[request.SessionId].Allowlist);
    }

    [Fact]
    public async Task No_ready_worker_answers_null() => Assert.Null(await Client().AssignAsync(Request(), default));

    [Fact]
    public async Task A_wrong_token_is_refused() =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<HttpRequestException>(
            () => Client("wrong").AssignAsync(Request(), default))).StatusCode);

    [Fact]
    public async Task Invalid_requests_are_refused()
    {
        using var http = Factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await http.PostAsync(AssignmentEndpoints.Path,
            new StringContent("""{"session_id":"00000000-0000-0000-0000-000000000000","region":"in"}""", null, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("validation_failed", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(_publisher.Sent);
    }

    [Fact]
    public async Task Unauthenticated_internal_requests_are_refused_before_the_body_is_read()
    {
        using var http = Factory.CreateClient();
        using var response = await http.PostAsync(AssignmentEndpoints.Path, new StringContent("not json", null, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Oversized_bodies_are_refused()
    {
        using var http = Factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await http.PostAsync(AssignmentEndpoints.Path,
            new StringContent("{\"x\":\"" + new string('a', 20_000) + "\"}", null, "application/json"));
        Assert.True((int)response.StatusCode is 400 or 413, response.StatusCode.ToString());
        Assert.Empty(_publisher.Sent);
    }

    private static TestJobRequest TestJob(string kind = "test_login", string region = "in") =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), kind, region,
            System.Text.Json.JsonDocument.Parse("""{"app":{"name":"A"},"credential_ref":"tenant/t/app/a/login"}""").RootElement);

    [Fact]
    public async Task Test_job_goes_to_a_ready_worker_with_a_job_token()
    {
        _pool.Ready.Enqueue("w-7");
        var request = TestJob("test_playbook");

        Assert.True(await Client().DispatchAsync(request, default));

        var sent = Assert.Single(_publisher.Sent);
        Assert.Equal("worker.w-7", sent.RoutingKey);
        Assert.True(sent.Mandatory);
        var message = Assert.IsType<RunTestJob>(sent.Message);
        Assert.Equal((request.JobId, request.TenantId, RunTestJobKind.Test_playbook), (message.JobId, message.TenantId, message.Kind));
        Assert.Equal("tenant/t/app/a/login", message.Spec.GetProperty("credential_ref").GetString());
        var token = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(message.WorkerToken);
        Assert.Equal(request.JobId.ToString(), token.GetClaim(DemoAgent.Shared.Auth.WorkerTokens.JobClaim).Value);
        Assert.False(token.TryGetClaim(DemoAgent.Shared.Auth.WorkerTokens.SessionClaim, out _));
    }

    [Fact]
    public async Task Test_job_without_a_ready_worker_or_with_a_bad_request_is_not_sent()
    {
        Assert.True(Client().Available);
        Assert.False(await Client().DispatchAsync(TestJob(), default));
        await Assert.ThrowsAsync<HttpRequestException>(() => Client().DispatchAsync(TestJob(kind: "explore"), default));
        await Assert.ThrowsAsync<HttpRequestException>(() => Client().DispatchAsync(TestJob(region: "eu"), default));
        _pool.Ready.Enqueue("w-gone");
        _publisher.Unroutable.Add("worker.w-gone");
        Assert.False(await Client().DispatchAsync(TestJob(), default));
        _pool.Ready.Enqueue("w-8");
        _publisher.Throw = true;
        Assert.False(await Client().DispatchAsync(TestJob(), default));
        Assert.Empty(_publisher.Sent);
    }

    [Fact]
    public void Test_job_problems_are_named()
    {
        Assert.Equal("The body is required.", OrchTestJobService.Problem(null, "in"));
        var ok = new OrchTestJob(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "test_login", "in",
            System.Text.Json.JsonDocument.Parse("{}").RootElement);
        Assert.Null(OrchTestJobService.Problem(ok, "in"));
        Assert.NotNull(OrchTestJobService.Problem(ok with { JobId = Guid.Empty }, "in"));
        Assert.NotNull(OrchTestJobService.Problem(ok with { Spec = System.Text.Json.JsonDocument.Parse("[]").RootElement }, "in"));
    }

    [Fact]
    public async Task Liveness_does_not_need_the_backends()
    {
        using var http = Factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/live")).StatusCode);
    }
}
