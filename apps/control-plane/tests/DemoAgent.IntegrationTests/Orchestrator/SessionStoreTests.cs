extern alias orchestrator;

using DemoAgent.IntegrationTests.Database;
using DemoAgent.Shared.Contracts;
using Npgsql;
using orchestrator::DemoAgent.Orchestrator.Sessions;

namespace DemoAgent.IntegrationTests.Orchestrator;

/// <summary>The Orchestrator's session updates against the real schema, as the ops role.</summary>
[Trait("Category", "Integration")]
public sealed class SessionStoreTests(TwoTenantsFixture fixture) : IClassFixture<TwoTenantsFixture>, IAsyncLifetime
{
    private NpgsqlDataSource? _ops;

    private PostgresSessionStore Store => new(_ops ?? throw new InvalidOperationException("Not initialised."), TimeProvider.System);

    public Task InitializeAsync()
    {
        _ops = NpgsqlDataSource.Create(fixture.Db.ConnectionFor(Roles.Ops));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_ops is not null)
        {
            await _ops.DisposeAsync();
        }
    }

    /// <summary>A copy of tenant B's seeded session with the given status and worker.</summary>
    private async Task<Guid> SessionAsync(string status, string? worker = "w-1", bool started = false)
    {
        var id = Guid.CreateVersion7();
        var overrides = $"jsonb_build_object('id', '{id}', 'status', '{status}', 'worker_id', {(worker is null ? "NULL" : $"'{worker}'")}, "
            + $"'started_at', {(started ? "now() - interval '90 seconds'" : "NULL")}, 'ended_at', NULL, 'end_reason', NULL, "
            + "'duration_s', NULL, 'link_token_id', NULL)";
        await fixture.Db.ScalarAsync<int>($"""
            INSERT INTO core.sessions
            SELECT (jsonb_populate_record(NULL::core.sessions, to_jsonb(s) || {overrides})).*
            FROM core.sessions s WHERE s.id = '{fixture.SessionB}' RETURNING 1
            """);
        return id;
    }

    private Task<string?> StatusAsync(Guid id) => fixture.Db.ScalarAsync<string>($"SELECT status FROM core.sessions WHERE id = '{id}'");

    private static SessionCompleted Completed(Guid session, Guid tenant, EndReason reason) => new($"tenants/{tenant}/s/{session}/log",
        session, 0.42, reason, DateTimeOffset.UtcNow, Guid.CreateVersion7(), null, null, $"tenants/{Guid.Empty}/stolen", 1,
        DateTimeOffset.UtcNow, session, tenant, $"tenants/{tenant}/s/{session}/t",
        new Usage(95.4, 1000, 200, 0, 3, 40, 60, 900));

    [Fact]
    public async Task A_busy_heartbeat_from_the_assigned_worker_takes_the_session_live()
    {
        var id = await SessionAsync("assigned");
        Assert.False(await Store.MarkLiveAsync(id, "someone-else", default));
        Assert.True(await Store.MarkLiveAsync(id, "w-1", default));
        Assert.False(await Store.MarkLiveAsync(id, "w-1", default));
        Assert.Equal("live", await StatusAsync(id));
        Assert.True(await fixture.Db.ScalarAsync<bool>($"SELECT started_at IS NOT NULL FROM core.sessions WHERE id = '{id}'"));
    }

    [Fact]
    public async Task Completion_records_the_outcome_once()
    {
        var id = await SessionAsync("live", started: true);
        Assert.True(await Store.CompleteAsync(Completed(id, fixture.TenantB, EndReason.Buyer_done), "w-1", default));
        Assert.False(await Store.CompleteAsync(Completed(id, fixture.TenantB, EndReason.Idle), "w-1", default));
        Assert.Equal("completed", await StatusAsync(id));
        Assert.Equal("buyer_done", await fixture.Db.ScalarAsync<string>($"SELECT end_reason FROM core.sessions WHERE id = '{id}'"));
        Assert.Equal(95, await fixture.Db.ScalarAsync<int>($"SELECT duration_s FROM core.sessions WHERE id = '{id}'"));
        Assert.Equal(1000m, await fixture.Db.ScalarAsync<decimal>(
            $"SELECT (usage->>'llm_input_tokens')::numeric FROM core.sessions WHERE id = '{id}'"));
        Assert.Equal($"tenants/{fixture.TenantB}/s/{id}/t",
            await fixture.Db.ScalarAsync<string>($"SELECT transcript_ref FROM core.sessions WHERE id = '{id}'"));
        Assert.Null(await fixture.Db.ScalarAsync<string>($"SELECT recording_ref FROM core.sessions WHERE id = '{id}'"));
        Assert.Equal(0.42m, await fixture.Db.ScalarAsync<decimal>($"SELECT cost_usd FROM core.sessions WHERE id = '{id}'"));
    }

    [Fact]
    public async Task Another_workers_completion_changes_nothing()
    {
        var id = await SessionAsync("live", started: true);
        Assert.False(await Store.CompleteAsync(Completed(id, fixture.TenantB, EndReason.Buyer_done), "w-2", default));
        Assert.False(await Store.FailAsync(id, fixture.TenantB, "w-2", "worker_error", default));
        Assert.Equal("live", await StatusAsync(id));
    }

    [Fact]
    public async Task A_worker_error_fails_the_session()
    {
        var id = await SessionAsync("live", started: true);
        Assert.True(await Store.CompleteAsync(Completed(id, fixture.TenantB, EndReason.Worker_error), "w-1", default));
        Assert.Equal("failed", await StatusAsync(id));
    }

    [Fact]
    public async Task A_message_naming_another_tenant_changes_nothing()
    {
        var id = await SessionAsync("live", started: true);
        Assert.False(await Store.CompleteAsync(Completed(id, Guid.CreateVersion7(), EndReason.Buyer_done), "w-1", default));
        Assert.False(await Store.FailAsync(id, Guid.CreateVersion7(), "w-1", "worker_error", default));
        Assert.Equal("live", await StatusAsync(id));
    }

    [Fact]
    public async Task Heartbeat_loss_fails_only_open_sessions()
    {
        var open = await SessionAsync("live", started: true);
        Assert.True(await Store.FailAsync(open, fixture.TenantB, "w-1", "worker_error", default));
        Assert.Equal("failed", await StatusAsync(open));
        Assert.InRange(await fixture.Db.ScalarAsync<int>($"SELECT duration_s FROM core.sessions WHERE id = '{open}'"), 85, 200);
        Assert.False(await Store.FailAsync(fixture.SessionB, fixture.TenantB, "w-1", "worker_error", default));
        Assert.Equal("completed", await StatusAsync(fixture.SessionB));
    }
}
