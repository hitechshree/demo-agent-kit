extern alias orchestrator;

using System.Diagnostics.Metrics;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Egress;
using DemoAgent.Shared.Messaging;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using orchestrator::DemoAgent.Orchestrator;
using orchestrator::DemoAgent.Orchestrator.Api;
using orchestrator::DemoAgent.Orchestrator.Assignment;
using orchestrator::DemoAgent.Orchestrator.Messaging;
using orchestrator::DemoAgent.Orchestrator.Pool;
using orchestrator::DemoAgent.Orchestrator.Sessions;
using orchestrator::DemoAgent.Orchestrator.Tokens;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace DemoAgent.UnitTests.Orchestrator;

public sealed class OrchestratorUnitTests : IDisposable
{
    private const string LiveKitKey = "APIdevkey123";
    private const string LiveKitSecret = "livekit-secret-livekit-secret-livekit-secret-0001";
    private const string WorkerKey = "worker-signing-key-worker-signing-key-000000001";

    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly FakePool _pool = new();
    private readonly FakePublisher _publisher = new();
    private readonly FakeSessionStore _sessions = new();
    private readonly FakeEgressStore _egress = new();

    public void Dispose() => _services.Dispose();

    private static OrchestratorOptions Options(int timeoutMs = 300) => new()
    {
        Region = "in", AssignTimeoutMs = timeoutMs, LiveKitUrl = "ws://livekit:7880", LiveKitPublicUrl = "wss://lk.example",
        FastModel = "p/fast", StrongModel = "p/strong", SessionIdleSeconds = 120,
    };

    private OrchestratorMetrics Metrics() => new(_services.GetRequiredService<IMeterFactory>());

    private static TokenMinter Minter(TimeProvider? clock = null) => new(LiveKitKey, LiveKitSecret, WorkerKey, clock ?? TimeProvider.System);

    private AssignmentService Service(OrchestratorMetrics metrics, int timeoutMs = 300) =>
        new(_pool, _publisher, Minter(), _egress, MsOptions.Create(Options(timeoutMs)), metrics, TimeProvider.System,
            NullLogger<AssignmentService>.Instance);

    private static AssignRequest Request(Guid? visitor = null) => new(Guid.CreateVersion7(), Guid.CreateVersion7(), "in",
        Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "widget", "hi",
        new AssignVisitor(visitor, "Priya", "priya@acme.test", "Acme"), 30, "tenants/t/apps/a/login");

    [Fact]
    public async Task Assigns_a_ready_worker_and_sends_it_the_session()
    {
        using var metrics = Metrics();
        using var collector = new MetricCollector<double>(_services.GetRequiredService<IMeterFactory>(), OrchestratorMetrics.MeterName,
            "assign_wait_ms");
        _pool.Ready.Enqueue("w-1");
        var request = Request(Guid.CreateVersion7());

        var result = await Service(metrics).AssignAsync(request, default);

        Assert.NotNull(result);
        Assert.Equal(("w-1", "wss://lk.example"), (result.WorkerId, result.LiveKitUrl));
        var sent = Assert.Single(_publisher.Sent);
        Assert.Equal((string.Empty, "worker.w-1", true), (sent.Exchange, sent.RoutingKey, sent.Mandatory));
        Assert.Equal(AssignmentService.MessageExpiry, sent.Expiration);
        var message = Assert.IsType<AssignSession>(sent.Message);
        Assert.Equal(request.SessionId, message.SessionId);
        Assert.Equal(request.SessionId, message.CorrelationId);
        Assert.Equal(request.TenantId, message.TenantId);
        Assert.Equal(SessionChannel.Widget, message.Channel);
        Assert.Equal("s_" + request.SessionId.ToString("N"), message.Livekit.Room);
        Assert.Equal("ws://livekit:7880", message.Livekit.Url);
        Assert.Equal((120, 30), (message.Limits.IdleSeconds, message.Limits.MaxMinutes));
        Assert.Equal(("p/fast", "p/strong"), (message.ModelRouting.Fast, message.ModelRouting.Strong));
        Assert.Equal(request.Visitor.VisitorId, message.Visitor.VisitorId);
        Assert.Equal("tenants/t/apps/a/login", message.CredentialRef);
        Assert.False(string.IsNullOrEmpty(message.WorkerToken));
        Assert.Equal("w-1", _pool.Assignments[request.SessionId].WorkerId);
        var json = System.Text.Encoding.UTF8.GetString(MessageJson.Serialize(message));
        Assert.Contains("\"channel\":\"widget\"", json, StringComparison.Ordinal);
        Assert.Contains("\"schema_version\":1", json, StringComparison.Ordinal);
        Assert.Equal("assigned", collector.LastMeasurement?.Tags["outcome"]);
    }

    [Fact]
    public async Task Grants_egress_before_sending_and_passes_the_token_to_the_worker()
    {
        using var metrics = Metrics();
        _pool.Ready.Enqueue("w-1");
        var request = Request() with { UrlAllowlist = ["https://app.acme.test/**"] };

        Assert.NotNull(await Service(metrics).AssignAsync(request, default));

        var message = Assert.IsType<AssignSession>(Assert.Single(_publisher.Sent).Message);
        Assert.NotNull(message.EgressProxyToken);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", message.EgressProxyToken);
        var grant = _egress.Sessions[request.SessionId];
        Assert.Equal(request.AppId, grant.AppId);
        Assert.Equal(["https://app.acme.test/**"], grant.Allowlist);
        Assert.Equal(EgressKeys.TokenSha256(message.EgressProxyToken), grant.TokenSha256);
        Assert.Equal(30, grant.MaxMinutes);
        Assert.DoesNotContain(message.EgressProxyToken, grant.TokenSha256, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_an_allowlist_no_egress_is_granted()
    {
        using var metrics = Metrics();
        _pool.Ready.Enqueue("w-1");
        Assert.NotNull(await Service(metrics).AssignAsync(Request(), default));
        Assert.Null(Assert.IsType<AssignSession>(Assert.Single(_publisher.Sent).Message).EgressProxyToken);
        Assert.Empty(_egress.Sessions);
    }

    [Fact]
    public async Task No_capacity_revokes_the_egress_grant()
    {
        using var metrics = Metrics();
        var request = Request() with { UrlAllowlist = ["https://app.acme.test/**"] };
        Assert.Null(await Service(metrics, timeoutMs: 150).AssignAsync(request, default));
        Assert.Equal([request.SessionId], _egress.Revoked);
        Assert.Empty(_egress.Sessions);
    }

    [Fact]
    public async Task A_caller_cancel_revokes_the_egress_grant()
    {
        using var metrics = Metrics();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var request = Request() with { UrlAllowlist = ["https://app.acme.test/**"] };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Service(metrics, timeoutMs: 5000).AssignAsync(request, cts.Token));
        Assert.Equal([request.SessionId], _egress.Revoked);
    }

    [Fact]
    public async Task A_failed_revoke_is_left_to_the_ttl()
    {
        using var metrics = Metrics();
        _egress.FailRevoke = true;
        var request = Request() with { UrlAllowlist = ["https://app.acme.test/**"] };
        Assert.Null(await Service(metrics, timeoutMs: 150).AssignAsync(request, default));
        Assert.Single(_egress.Sessions);
    }

    [Fact]
    public async Task A_failed_grant_answers_no_capacity_without_taking_a_worker()
    {
        using var metrics = Metrics();
        _pool.Ready.Enqueue("w-1");
        _egress.Fail = true;
        var request = Request() with { UrlAllowlist = ["https://app.acme.test/**"] };
        Assert.Null(await Service(metrics).AssignAsync(request, default));
        Assert.Empty(_publisher.Sent);
        Assert.Equal(["w-1"], _pool.Ready);
    }

    [Fact]
    public void Allowlist_limits_are_checked_before_a_worker_is_taken()
    {
        Assert.Null(AssignRequestRules.Problem(Request() with { UrlAllowlist = ["https://a.test/**"] }, "in"));
        Assert.NotNull(AssignRequestRules.Problem(Request() with { UrlAllowlist = [" "] }, "in"));
        Assert.NotNull(AssignRequestRules.Problem(Request() with { UrlAllowlist = [new string('a', 501)] }, "in"));
        Assert.NotNull(AssignRequestRules.Problem(
            Request() with { UrlAllowlist = Enumerable.Repeat("https://a.test/**", 51).ToArray() }, "in"));
        Assert.Null(AssignRequestRules.Problem(Request() with { UrlAllowlist = ["https://*.acme.test/**"] }, "in"));
        Assert.Contains("wildcard", AssignRequestRules.Problem(
            Request() with { UrlAllowlist = ["https://app.acme.test/**", "https://*.com/**"] }, "in"), StringComparison.Ordinal);
    }

    [Fact]
    public void Proxy_tokens_are_random_and_hashed_as_lower_hex()
    {
        var a = EgressKeys.NewProxyToken();
        Assert.NotEqual(a, EgressKeys.NewProxyToken());
        Assert.Equal("9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08", EgressKeys.TokenSha256("test"));
        Assert.Equal("egress:session:" + Guid.Empty.ToString("D"), EgressKeys.SessionKey(Guid.Empty));
        Assert.Equal("egress:app:" + Guid.Empty.ToString("D"), EgressKeys.AppKey(Guid.Empty));
        Assert.Equal(TimeSpan.FromMinutes(40), EgressKeys.SessionTtl(30));
        Assert.Equal(TimeSpan.FromMinutes(11), EgressKeys.SessionTtl(0));
    }

    [Fact]
    public async Task The_no_redis_store_does_nothing()
    {
        var store = new NoEgressAllowlistStore();
        await store.GrantSessionAsync(Guid.Empty, Guid.Empty, [], "t", 1, default);
        await store.RevokeSessionAsync(Guid.Empty, default);
        await store.PublishAppAsync(Guid.Empty, [], default);
    }

    [Fact]
    public async Task A_worker_without_a_queue_is_skipped()
    {
        using var metrics = Metrics();
        _pool.Ready.Enqueue("gone");
        _pool.Ready.Enqueue("w-2");
        _publisher.Unroutable.Add("worker.gone");
        var result = await Service(metrics).AssignAsync(Request(), default);
        Assert.Equal("w-2", result?.WorkerId);
        Assert.Single(_pool.Assignments);
    }

    [Fact]
    public async Task No_ready_worker_before_the_timeout_answers_null()
    {
        using var metrics = Metrics();
        using var collector = new MetricCollector<double>(_services.GetRequiredService<IMeterFactory>(), OrchestratorMetrics.MeterName,
            "assign_wait_ms");
        var started = DateTimeOffset.UtcNow;
        Assert.Null(await Service(metrics, timeoutMs: 250).AssignAsync(Request(), default));
        Assert.InRange(DateTimeOffset.UtcNow - started, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(3));
        Assert.Equal("timeout", collector.LastMeasurement?.Tags["outcome"]);
        Assert.Empty(_publisher.Sent);
    }

    [Fact]
    public async Task A_caller_cancel_is_not_reported_as_no_capacity()
    {
        using var metrics = Metrics();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(metrics, timeoutMs: 5000).AssignAsync(Request(), cts.Token));
    }

    [Fact]
    public async Task An_unconfirmed_publish_answers_no_capacity_and_never_reuses_the_worker()
    {
        using var metrics = Metrics();
        _pool.Ready.Enqueue("w-3");
        _pool.Ready.Enqueue("w-4");
        _publisher.Throw = true;
        Assert.Null(await Service(metrics).AssignAsync(Request(), default));
        Assert.Empty(_pool.Assignments);
        Assert.Equal(["w-4"], _pool.Ready);
    }

    [Fact]
    public async Task A_lost_assignment_record_still_answers_the_assignment()
    {
        using var metrics = Metrics();
        _pool.Ready.Enqueue("w-5");
        _pool.FailRecord = true;
        Assert.Equal("w-5", (await Service(metrics).AssignAsync(Request(), default))?.WorkerId);
    }

    [Fact]
    public async Task Anonymous_visitors_get_the_nil_visitor_id_and_a_session_identity()
    {
        using var metrics = Metrics();
        _pool.Ready.Enqueue("w-4");
        var request = Request() with { Visitor = new AssignVisitor(null, null, null, null) };
        var result = await Service(metrics).AssignAsync(request, default);
        var message = Assert.IsType<AssignSession>(Assert.Single(_publisher.Sent).Message);
        Assert.Equal(Guid.Empty, message.Visitor.VisitorId);
        var token = new JsonWebToken(result!.VisitorToken);
        Assert.Equal("visitor_" + request.SessionId.ToString("N"), token.Subject);
    }

    [Fact]
    public async Task LiveKit_tokens_carry_the_room_grants()
    {
        var clock = new ManualClock();
        var minter = Minter(clock);
        var session = Guid.CreateVersion7();
        var visitor = new JsonWebToken(minter.VisitorToken(session, "visitor_x"));
        Assert.Equal(LiveKitKey, visitor.Issuer);
        Assert.Equal("visitor_x", visitor.Subject);
        Assert.Equal(clock.Now.UtcDateTime + TokenMinter.VisitorTokenLifetime, visitor.ValidTo);
        var video = visitor.GetPayloadValue<System.Text.Json.JsonElement>("video");
        Assert.Equal(TokenMinter.RoomFor(session), video.GetProperty("room").GetString());
        Assert.True(video.GetProperty("roomJoin").GetBoolean());
        Assert.Equal(["microphone"], video.GetProperty("canPublishSources").EnumerateArray().Select(e => e.GetString()));
        var agent = new JsonWebToken(minter.AgentToken(session, "w-1", 30));
        Assert.Equal("agent_w-1", agent.Subject);
        Assert.Equal(clock.Now.UtcDateTime.AddMinutes(40), agent.ValidTo);
        Assert.True(agent.GetPayloadValue<System.Text.Json.JsonElement>("video").GetProperty("agent").GetBoolean());

        var validation = new TokenValidationParameters
        {
            ValidIssuer = LiveKitKey, ValidateAudience = false, ValidateLifetime = false,
            IssuerSigningKey = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(LiveKitSecret)),
        };
        Assert.True((await new JsonWebTokenHandler().ValidateTokenAsync(visitor.EncodedToken, validation)).IsValid);
    }

    [Fact]
    public async Task Worker_tokens_are_scoped_to_one_session()
    {
        var session = Guid.CreateVersion7();
        var tenant = Guid.CreateVersion7();
        var token = Minter().WorkerToken(session, tenant, "w-1", 30);
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, DemoAgent.Shared.Auth.WorkerTokens.Validation(WorkerKey));
        Assert.True(result.IsValid);
        Assert.Equal(session.ToString(), result.Claims["session_id"]);
        Assert.Equal(tenant.ToString(), result.Claims["tenant_id"]);
        Assert.Equal("worker", result.Claims["scope"]);
        var forged = await new JsonWebTokenHandler().ValidateTokenAsync(token, DemoAgent.Shared.Auth.WorkerTokens.Validation(WorkerKey.Replace('1', '2')));
        Assert.False(forged.IsValid);
    }

    [Fact]
    public void Short_signing_keys_are_refused() =>
        Assert.Throws<ArgumentException>(() => new TokenMinter(LiveKitKey, "short", WorkerKey, TimeProvider.System));

    [Fact]
    public async Task Sweeper_fails_sessions_whose_worker_went_silent()
    {
        var clock = new ManualClock();
        using var metrics = Metrics();
        var sweeper = new PoolSweeper(_pool, _sessions, MsOptions.Create(Options()), metrics, clock, NullLogger<PoolSweeper>.Instance);
        var tenant = Guid.CreateVersion7();
        var dead = new WorkerAssignmentRecord(Guid.CreateVersion7(), tenant, "dead", clock.Now - TimeSpan.FromMinutes(1));
        var alive = new WorkerAssignmentRecord(Guid.CreateVersion7(), tenant, "alive", clock.Now - TimeSpan.FromMinutes(1));
        var fresh = new WorkerAssignmentRecord(Guid.CreateVersion7(), tenant, "starting", clock.Now - TimeSpan.FromSeconds(5));
        foreach (var a in new[] { dead, alive, fresh })
        {
            _pool.Assignments[a.SessionId] = a;
        }

        _pool.Alive.Add("alive");
        _pool.Ready.Enqueue("r1");
        _pool.StaleToRemove = 2;

        await sweeper.SweepAsync(default);

        Assert.Equal([(dead.SessionId, tenant, "dead", PoolSweeper.HeartbeatLostReason)], _sessions.Failed);
        Assert.Equal(2, _pool.Assignments.Count);
        Assert.Equal(1, metrics.ReadyWorkers("in"));
    }

    private static WorkerHeartbeat Heartbeat(WorkerHeartbeatState state, Guid? session) => new("sha", "131", null, 1, 100,
        Guid.CreateVersion7(), "in", 1, DateTimeOffset.UtcNow, session, state, "w-1");

    [Fact]
    public async Task Busy_heartbeats_take_only_the_assigned_session_live()
    {
        var handler = new HeartbeatHandler(_sessions, _pool, MsOptions.Create(Options()), NullLogger<HeartbeatHandler>.Instance);
        var session = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        _pool.Assignments[session] = new WorkerAssignmentRecord(session, Guid.CreateVersion7(), "w-1", DateTimeOffset.UtcNow);
        _pool.Assignments[other] = new WorkerAssignmentRecord(other, Guid.CreateVersion7(), "w-2", DateTimeOffset.UtcNow);
        await handler.HandleAsync(Heartbeat(WorkerHeartbeatState.Ready, null), default);
        await handler.HandleAsync(Heartbeat(WorkerHeartbeatState.Busy, null), default);
        await handler.HandleAsync(Heartbeat(WorkerHeartbeatState.Busy, other), default);
        await handler.HandleAsync(Heartbeat(WorkerHeartbeatState.Busy, Guid.CreateVersion7()), default);
        await handler.HandleAsync(Heartbeat(WorkerHeartbeatState.Busy, session), default);
        Assert.Equal([(session, "w-1")], _sessions.Live);
    }

    [Fact]
    public async Task Heartbeats_record_worker_load_for_the_orchestrators_region()
    {
        using var metrics = Metrics();
        using var cpu = new MetricCollector<double>(_services.GetRequiredService<IMeterFactory>(), OrchestratorMetrics.MeterName,
            "worker_cpu_pct");
        using var mem = new MetricCollector<double>(_services.GetRequiredService<IMeterFactory>(), OrchestratorMetrics.MeterName,
            "worker_mem_mb");
        var handler = new HeartbeatHandler(_sessions, _pool, MsOptions.Create(Options()), NullLogger<HeartbeatHandler>.Instance, metrics);
        await handler.HandleAsync(Heartbeat(WorkerHeartbeatState.Ready, null), default);
        metrics.RecordWorkerLoad("in", "busy", double.NaN, 1e9);

        var first = cpu.GetMeasurementSnapshot()[0];
        Assert.Equal((1.0, "in", "ready"), (first.Value, first.Tags["region"], first.Tags["state"]));
        Assert.Equal([100.0, 1_000_000.0], mem.GetMeasurementSnapshot().Select(m => m.Value));
        Assert.Equal(0, cpu.GetMeasurementSnapshot()[1].Value);
    }

    [Fact]
    public async Task Completion_is_recorded_for_the_assigned_worker_and_the_assignment_dropped()
    {
        var session = Guid.CreateVersion7();
        var tenant = Guid.CreateVersion7();
        _pool.Assignments[session] = new WorkerAssignmentRecord(session, tenant, "w-1", DateTimeOffset.UtcNow);
        var handler = new SessionCompletedHandler(_sessions, _pool, MsOptions.Create(Options()), NullLogger<SessionCompletedHandler>.Instance);
        static SessionCompleted Message(Guid session, Guid tenant) => new(null, session, 0, EndReason.Buyer_left, DateTimeOffset.UtcNow,
            Guid.CreateVersion7(), null, null, null, 1, DateTimeOffset.UtcNow, session, tenant, null, new Usage(60, 0, 0, 0, 0, 0, 0, 0));

        await handler.HandleAsync(Message(session, Guid.CreateVersion7()), default);
        await handler.HandleAsync(Message(Guid.CreateVersion7(), tenant), default);
        Assert.Empty(_sessions.Completed);

        await handler.HandleAsync(Message(session, tenant), default);
        Assert.Equal("w-1", Assert.Single(_sessions.Completed).Worker);
        Assert.Empty(_pool.Assignments);
    }

    [Fact]
    public void Completion_values_are_bounded_and_refs_stay_in_the_tenant()
    {
        var tenant = Guid.CreateVersion7();
        Assert.Equal("tenants/" + tenant + "/sessions/s/t.json", CompletionValues.TenantRef("tenants/" + tenant + "/sessions/s/t.json", tenant));
        Assert.Null(CompletionValues.TenantRef("tenants/" + Guid.CreateVersion7() + "/x", tenant));
        Assert.Null(CompletionValues.TenantRef("tenants/" + tenant + "/../other/x", tenant));
        Assert.Null(CompletionValues.TenantRef(null, tenant));
        Assert.Equal(0m, CompletionValues.CostUsd(-5));
        Assert.Equal(0m, CompletionValues.CostUsd(double.NaN));
        Assert.Equal(CompletionValues.MaxCostUsd, CompletionValues.CostUsd(1e30));
        Assert.Equal(CompletionValues.MaxDurationSeconds, CompletionValues.DurationSeconds(new Usage(1e9, 0, 0, 0, 0, 0, 0, 0)));
        Assert.Equal(0, CompletionValues.Bounded(new Usage(-1, -2, 0, 0, 0, 0, 0, 0)).LlmInputTokens);
    }

    [Fact]
    public void Requests_are_checked_before_a_worker_is_taken()
    {
        Assert.Null(AssignRequestRules.Problem(Request(), "in"));
        Assert.NotNull(AssignRequestRules.Problem(null, "in"));
        Assert.NotNull(AssignRequestRules.Problem(Request(), "eu"));
        Assert.NotNull(AssignRequestRules.Problem(Request() with { Channel = "Widget\"" }, "in"));
        Assert.NotNull(AssignRequestRules.Problem(Request() with { Visitor = null! }, "in"));
        Assert.NotNull(AssignRequestRules.Problem(Request() with { AppId = Guid.Empty }, "in"));
        Assert.NotNull(AssignRequestRules.Problem(Request() with { MaxMinutes = 0 }, "in"));
        Assert.NotNull(AssignRequestRules.Problem(Request() with { CredentialRef = " " }, "in"));
        Assert.NotNull(AssignRequestRules.Problem(Request() with { Visitor = new AssignVisitor(null, new string('x', 201), null, null) }, "in"));
        Assert.NotNull(AssignRequestRules.Problem(Request() with
        {
            FeatureFlags = Enumerable.Range(0, 51).ToDictionary(i => "f" + i, _ => true),
        }, "in"));
        Assert.Equal(SessionChannel.Meeting, AssignRequestRules.ParseChannel("meeting"));
    }

    [Fact]
    public void Worker_ids_are_restricted()
    {
        Assert.True(WorkerIds.IsValid("w-0a1b2c"));
        Assert.False(WorkerIds.IsValid("heartbeat.x"));
        Assert.False(WorkerIds.IsValid("W-1"));
        Assert.False(WorkerIds.IsValid(new string('a', 65)));
        Assert.False(WorkerIds.IsValid(null));
    }

    [Fact]
    public void Contract_enums_use_their_wire_names()
    {
        Assert.Equal("worker_error", ContractEnums.Wire(EndReason.Worker_error));
        Assert.Equal("buyer_left", ContractEnums.Wire(EndReason.Buyer_left));
    }

    [Fact]
    public void Missing_settings_are_named()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => OrchestratorSetup.RequireSettings(new OrchestratorOptions(), true));
        Assert.Contains("REDIS_URL", ex.Message, StringComparison.Ordinal);
        Assert.Contains("ORCHESTRATOR_API_TOKEN", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("LIVEKIT_URL", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Weak_api_tokens_and_plain_visitor_urls_are_refused()
    {
        OrchestratorOptions Complete() => new()
        {
            RedisUrl = "redis://r", RabbitMqUrl = "amqp://q", OpsConnection = "Host=x", LiveKitApiKey = "k",
            LiveKitApiSecret = "s", WorkerTokenSigningKey = "w", ApiToken = new string('t', 40), LiveKitPublicUrl = "wss://lk",
        };
        OrchestratorSetup.RequireSettings(Complete(), developmentLike: false);
        var weak = Complete();
        weak.ApiToken = "<generate>";
        Assert.Throws<InvalidOperationException>(() => OrchestratorSetup.RequireSettings(weak, true));
        var plain = Complete();
        plain.LiveKitPublicUrl = "ws://lk";
        OrchestratorSetup.RequireSettings(plain, developmentLike: true);
        Assert.Throws<InvalidOperationException>(() => OrchestratorSetup.RequireSettings(plain, developmentLike: false));
    }

    [Fact]
    public void Service_tokens_compare_exactly()
    {
        Assert.True(AssignmentEndpoints.Matches("abc", "abc"));
        Assert.False(AssignmentEndpoints.Matches("abd", "abc"));
        Assert.False(AssignmentEndpoints.Matches(string.Empty, "abc"));
    }

    [Fact]
    public void Visitor_url_falls_back_to_the_worker_url()
    {
        Assert.Equal("ws://lk", new OrchestratorOptions { LiveKitUrl = "ws://lk" }.VisitorLiveKitUrl);
        Assert.Equal("wss://pub", new OrchestratorOptions { LiveKitUrl = "ws://lk", LiveKitPublicUrl = "wss://pub" }.VisitorLiveKitUrl);
    }
}
