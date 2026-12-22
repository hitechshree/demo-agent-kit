extern alias postprocessing;

using System.Globalization;
using DemoAgent.Core.Api.Seed;
using DemoAgent.IntegrationTests.Database;
using DemoAgent.Shared.Metering;
using Npgsql;
using postprocessing::DemoAgent.PostProcessing.Metering;

namespace DemoAgent.IntegrationTests.PostProcessing;

/// <summary>Metering into core.usage_monthly as the app role under RLS: once per session, per UTC month (ADR 0027).</summary>
[Trait("Category", "Integration")]
public sealed class UsageStoreTests(TwoTenantsFixture fixture) : IClassFixture<TwoTenantsFixture>, IAsyncLifetime
{
    private NpgsqlDataSource? _app;

    private PostgresUsageStore Store => new(_app ?? throw new InvalidOperationException("Not initialised."));

    public Task InitializeAsync()
    {
        _app = NpgsqlDataSource.Create(fixture.Db.ConnectionFor(Roles.App));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <summary>A copy of tenant B's seeded session with the given end, duration, cost and channel.</summary>
    private async Task<Guid> SessionAsync(string status, DateTimeOffset? ended, int? duration, decimal cost = 0m, string channel = "link")
    {
        var id = Guid.CreateVersion7();
        var endedSql = ended is { } e ? $"'{e:O}'" : "NULL";
        var durationSql = duration?.ToString(CultureInfo.InvariantCulture) ?? "NULL";
        await fixture.Db.ScalarAsync<int>(string.Create(CultureInfo.InvariantCulture, $"""
            INSERT INTO core.sessions
            SELECT (jsonb_populate_record(NULL::core.sessions, to_jsonb(s) || jsonb_build_object('id', '{id}', 'link_token_id', NULL,
              'status', '{status}', 'channel', '{channel}', 'cost_usd', {cost}))).*
            FROM core.sessions s WHERE s.id = '{fixture.SessionB}' RETURNING 1
            """));
        await fixture.Db.ScalarAsync<int>(
            $"UPDATE core.sessions SET ended_at = {endedSql}, duration_s = {durationSql} WHERE id = '{id}' RETURNING 1");
        return id;
    }

    private Task<decimal> MinutesAsync(Guid tenant, string month) =>
        fixture.Db.ScalarAsync<decimal>($"SELECT COALESCE(sum(minutes), 0) FROM core.usage_monthly WHERE tenant_id = '{tenant}' AND month = '{month}'");

    [Fact]
    public async Task A_session_is_added_once_rounded_up_into_its_utc_month()
    {
        // 23:30 UTC on 31 Jan 2025 is February in India, but usage months are UTC.
        var ended = new DateTimeOffset(2025, 1, 31, 23, 30, 0, TimeSpan.Zero);
        var first = await SessionAsync("completed", ended, 61, 0.1234m, channel: "meeting");
        var second = await SessionAsync("failed", ended.AddMinutes(-5), 120, 1m);

        var result = await Store.MeterAsync(fixture.TenantB, first, default);
        Assert.Equal((MeterOutcome.Metered, 2), (result.Outcome, result.BilledMinutes));
        Assert.Equal((new DateOnly(2025, 1, 1), 2m, "starter", (int?)null, "Other"),
            (result.Usage!.Month, result.Usage.Minutes, result.Usage.Plan, result.Usage.AllowanceOverride, result.Usage.TenantName));
        Assert.Equal(MeterOutcome.AlreadyMetered, (await Store.MeterAsync(fixture.TenantB, first, default)).Outcome);
        Assert.Equal(MeterOutcome.Metered, (await Store.MeterAsync(fixture.TenantB, second, default)).Outcome);

        Assert.Equal(4m, await MinutesAsync(fixture.TenantB, "2025-01-01"));
        Assert.Equal(0m, await MinutesAsync(fixture.TenantB, "2025-02-01"));
        Assert.Equal(2, await fixture.Db.ScalarAsync<int>(
            $"SELECT sessions FROM core.usage_monthly WHERE tenant_id = '{fixture.TenantB}' AND month = '2025-01-01'"));
        Assert.Equal(2m, await fixture.Db.ScalarAsync<decimal>(
            $"SELECT meeting_minutes FROM core.usage_monthly WHERE tenant_id = '{fixture.TenantB}' AND month = '2025-01-01'"));
        Assert.Equal(1.1234m, await fixture.Db.ScalarAsync<decimal>(
            $"SELECT cost_usd FROM core.usage_monthly WHERE tenant_id = '{fixture.TenantB}' AND month = '2025-01-01'"));
    }

    [Fact]
    public async Task Concurrent_deliveries_of_one_completion_meter_it_once()
    {
        var id = await SessionAsync("completed", new DateTimeOffset(2025, 4, 2, 10, 0, 0, TimeSpan.Zero), 600);
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Store.MeterAsync(fixture.TenantB, id, default)));
        Assert.Single(results, r => r.Outcome == MeterOutcome.Metered);
        Assert.Equal(10m, await MinutesAsync(fixture.TenantB, "2025-04-01"));
    }

    [Fact]
    public async Task Open_unknown_and_other_tenants_sessions_are_not_metered()
    {
        var open = await SessionAsync("live", null, null);
        Assert.Equal(MeterOutcome.NotEnded, (await Store.MeterAsync(fixture.TenantB, open, default)).Outcome);
        Assert.Equal(MeterOutcome.NotFound, (await Store.MeterAsync(fixture.TenantB, Guid.CreateVersion7(), default)).Outcome);

        // RLS: tenant A cannot meter (or even see) tenant B's session, and nothing is written for either tenant.
        var foreign = await SessionAsync("completed", new DateTimeOffset(2025, 5, 3, 0, 0, 0, TimeSpan.Zero), 300);
        Assert.Equal(MeterOutcome.NotFound, (await Store.MeterAsync(DevSeeder.InternalTenantId, foreign, default)).Outcome);
        Assert.Equal(0m, await MinutesAsync(DevSeeder.InternalTenantId, "2025-05-01"));
        Assert.Null(await fixture.Db.ScalarAsync<DateTime?>($"SELECT metered_at FROM core.sessions WHERE id = '{foreign}'"));
    }

    [Fact]
    public async Task Alerts_are_claimed_once_per_month_and_level_and_can_be_released()
    {
        var id = await SessionAsync("completed", new DateTimeOffset(2025, 6, 3, 0, 0, 0, TimeSpan.Zero), 60);
        await Store.MeterAsync(fixture.TenantB, id, default);
        var june = new DateOnly(2025, 6, 1);

        Assert.True(await Store.ClaimAlertAsync(fixture.TenantB, june, UsageAlertLevel.Warning, default));
        Assert.False(await Store.ClaimAlertAsync(fixture.TenantB, june, UsageAlertLevel.Warning, default));
        Assert.False(await Store.ClaimAlertAsync(DevSeeder.InternalTenantId, june, UsageAlertLevel.Warning, default));
        Assert.True(await Store.ClaimAlertAsync(fixture.TenantB, june, UsageAlertLevel.Reached, default));
        await Store.ReleaseAlertAsync(fixture.TenantB, june, UsageAlertLevel.Reached, default);
        Assert.True(await Store.ClaimAlertAsync(fixture.TenantB, june, UsageAlertLevel.Reached, default));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Store.ClaimAlertAsync(fixture.TenantB, june, UsageAlertLevel.None, default).GetAwaiter().GetResult());

        var again = (await Store.MeterAsync(fixture.TenantB, id, default)).Usage!;
        Assert.NotNull(again.Alert80SentAt);
        Assert.NotNull(again.Alert100SentAt);
    }

    [Fact]
    public async Task Alert_recipients_are_the_tenants_owners_and_admins_only()
    {
        Assert.Equal(["x@other.test"], await Store.AlertRecipientsAsync(fixture.TenantB, default));
        var a = await Store.AlertRecipientsAsync(DevSeeder.InternalTenantId, default);
        Assert.Equal(["owner@local.test", "admin@local.test"], a);
    }
}
