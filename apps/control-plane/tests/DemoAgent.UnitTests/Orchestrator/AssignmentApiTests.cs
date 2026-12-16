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

    [Fact]
    public async Task Liveness_does_not_need_the_backends()
    {
        using var http = Factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/live")).StatusCode);
    }
}
