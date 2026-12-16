using System.Net;
using System.Net.Http.Headers;
using System.Diagnostics.Metrics;
using System.Security.Claims;
using System.Text.Json;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Messaging;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Shared.Auth;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Task 1.5: the worker's session context endpoint and the session.events ingest (ADR 0015).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class WorkerApiTests(ApiFixture api)
{
    private const string Path = "/internal/v1/worker/session";

    private static string WorkerToken(Guid session, Guid tenant, string key = ApiFixture.WorkerKey, string scope = "worker",
        string issuer = WorkerTokens.Issuer) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = WorkerTokens.Audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "w-test", ["session_id"] = session.ToString(), ["tenant_id"] = tenant.ToString(), ["scope"] = scope,
            },
            SigningCredentials = new SigningCredentials(WorkerTokens.SigningKey(key), SecurityAlgorithms.HmacSha256),
        });

    private HttpClient Worker(string token)
    {
        var client = api.Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<Guid> NewSessionAsync(string status = "assigned", DateTimeOffset? endedAt = null)
    {
        var id = Guid.CreateVersion7();
        await using var db = api.DbA();
        var map = await db.ProductMaps.Where(m => m.AppId == DevSeeder.FixtureAppId && m.Status == "published")
            .OrderByDescending(m => m.Version).FirstAsync();
        var persona = await db.Personas.OrderBy(p => p.CreatedAt).FirstAsync();
        db.Sessions.Add(new DemoAgent.Core.Api.Data.Entities.Session
        {
            Id = id, TenantId = api.TenantA, AppId = DevSeeder.FixtureAppId, PersonaId = persona.Id, MapVersionId = map.Id,
            Channel = "widget", Status = status, Region = "in", WorkerId = "w-test", EndedAt = endedAt,
        });
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task Worker_reads_its_session_context_without_credentials()
    {
        var session = await NewSessionAsync();
        var body = await ApiAssert.Ok(await Worker(WorkerToken(session, api.TenantA)).GetAsync(new Uri(Path, UriKind.Relative)));

        Assert.Equal(session, body.GetProperty("session").GetProperty("id").GetGuid());
        var app = body.GetProperty("app");
        Assert.Equal(DevSeeder.FixtureAppId, app.GetProperty("id").GetGuid());
        // Login hints come from the pinned map version (import format, ADR 0021), not the app's login_script.
        Assert.Equal("Dashboard", app.GetProperty("home_marker").GetString());
        Assert.Equal("http://fixture-app:4000/login**", app.GetProperty("login_url_globs")[0].GetString());
        Assert.Equal("Globex", body.GetProperty("map").GetProperty("sample_data").GetProperty("customer").GetString());
        Assert.False(string.IsNullOrEmpty(body.GetProperty("map").GetProperty("app_summary").GetString()));
        Assert.Equal("http_hook", app.GetProperty("reset_method").GetString());
        Assert.NotEmpty(body.GetProperty("map").GetProperty("pages").EnumerateArray());
        Assert.Equal(3, body.GetProperty("map").GetProperty("forbidden_rules").GetArrayLength());
        Assert.True(body.GetProperty("tenant").GetProperty("recording_enabled").GetBoolean());
        Assert.Equal("password", app.GetProperty("login_method").GetString());
        Assert.DoesNotContain("credential", body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.False(app.TryGetProperty("login_script", out _));
        var playbook = body.GetProperty("map").GetProperty("playbooks").EnumerateArray().First();
        Assert.NotEmpty(playbook.GetProperty("trigger_phrases").EnumerateArray());
        Assert.Equal("navigate", playbook.GetProperty("steps")[0].GetProperty("tool").GetString());
        Assert.Equal(JsonValueKind.Object, playbook.GetProperty("success_check").ValueKind);
        Assert.True(playbook.GetProperty("version").GetInt32() >= 1);
    }

    [Fact]
    public async Task Worker_tokens_are_checked()
    {
        var session = await NewSessionAsync();
        var uri = new Uri(Path, UriKind.Relative);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Anonymous().GetAsync(uri)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Worker(WorkerToken(session, api.TenantA, key: "another-signing-key-0123456789abcdefgh")).GetAsync(uri)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Worker(WorkerToken(session, api.TenantA, issuer: "someone-else")).GetAsync(uri)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Worker(WorkerToken(session, api.TenantA, scope: "admin")).GetAsync(uri)).StatusCode);
        // An admin (RS256, IdP) token cannot read worker routes, and a worker token cannot reach admin routes.
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Worker(ApiFixture.Token(R.Owner, api.TenantA)).GetAsync(uri)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Worker(WorkerToken(session, api.TenantA)).GetAsync(new Uri("/v1/apps", UriKind.Relative))).StatusCode);
    }

    [Fact]
    public async Task Another_tenants_session_is_not_found_and_ended_sessions_conflict()
    {
        var session = await NewSessionAsync();
        await ApiAssert.NotFound(await Worker(WorkerToken(session, api.TenantB)).GetAsync(new Uri(Path, UriKind.Relative)));
        var ended = await NewSessionAsync("completed");
        await ApiAssert.Problem(await Worker(WorkerToken(ended, api.TenantA)).GetAsync(new Uri(Path, UriKind.Relative)),
            HttpStatusCode.Conflict, "conflict");
    }

    private static SessionEvent Event(Guid session, DateTimeOffset? ts = null, Guid? id = null, string payload = """{"text":"hi"}""",
        Guid? sessionOverride = null) =>
        new(SessionEventActor.Visitor, id ?? Guid.CreateVersion7(), 12, JsonDocument.Parse(payload).RootElement.Clone(),
            sessionOverride ?? session, null, ts ?? DateTimeOffset.UtcNow, "t_1", SessionEventType.Utterance_final);

    private static SessionEventBatch Batch(Guid session, Guid tenant, params SessionEvent[] events) =>
        new(session, events, Guid.CreateVersion7(), 1, DateTimeOffset.UtcNow, session, tenant);

    private async Task HandleAsync(SessionEventBatch batch)
    {
        using var scope = api.Factory.Services.CreateScope();
        var handler = new SessionEventBatchHandler(scope.ServiceProvider.GetRequiredService<DemoAgentDb>(),
            scope.ServiceProvider.GetRequiredService<TenantContext>(),
            scope.ServiceProvider.GetRequiredService<DemoAgent.Core.Api.Data.SessionEventPartitions>(), NullLogger<SessionEventBatchHandler>.Instance,
            scope.ServiceProvider.GetRequiredService<SessionEventMetrics>());
        await handler.HandleAsync(batch, default);
    }

    [Fact]
    public async Task Stored_events_feed_the_session_metrics_once()
    {
        var session = await NewSessionAsync("live");
        using var sessions = new MetricCollector<long>(api.Factory.Services.GetRequiredService<IMeterFactory>(),
            SessionEventMetrics.MeterName, "sessions_total");
        var ended = new SessionEvent(SessionEventActor.System, Guid.CreateVersion7(), null,
            JsonDocument.Parse("""{"end_reason": "buyer_done", "duration_s": 60}""").RootElement.Clone(), session, null,
            DateTimeOffset.UtcNow, null, SessionEventType.Session_ended);
        var batch = Batch(session, api.TenantA, ended);
        await HandleAsync(batch);
        await HandleAsync(batch); // redelivery: nothing new stored, nothing counted
        var measurement = Assert.Single(sessions.GetMeasurementSnapshot());
        Assert.Equal("buyer_done", measurement.Tags["end_reason"]);
    }

    private async Task<int> EventCountAsync(Guid session)
    {
        await using var db = api.DbA();
        return await db.SessionEvents.CountAsync(e => e.SessionId == session);
    }

    [Fact]
    public async Task Event_batches_are_stored_once_and_invalid_events_are_dropped()
    {
        var session = await NewSessionAsync("live");
        var first = Event(session);
        var batch = Batch(session, api.TenantA, first,
            Event(session, ts: DateTimeOffset.UtcNow.AddDays(-2)),
            Event(session, sessionOverride: Guid.CreateVersion7()),
            Event(session, payload: "[1,2]"),
            Event(session, payload: "{\"x\":\"" + new string('a', 17 * 1024) + "\"}"));
        await HandleAsync(batch);
        await HandleAsync(batch);
        Assert.Equal(1, await EventCountAsync(session));

        await using var db = api.DbA();
        var stored = await db.SessionEvents.SingleAsync(e => e.SessionId == session);
        Assert.Equal(first.EventId, stored.Id);
        Assert.Equal("utterance.final", stored.Type);
        Assert.Equal("visitor", stored.Actor);
        Assert.Equal(12, stored.LatencyMs);
    }

    [Fact]
    public async Task Event_batches_for_other_tenants_or_finished_sessions_are_ignored()
    {
        var session = await NewSessionAsync("live");
        await HandleAsync(Batch(session, api.TenantB, Event(session)));
        await HandleAsync(Batch(session, Guid.Empty, Event(session)));
        var done = await NewSessionAsync("completed", DateTimeOffset.UtcNow.AddHours(-1));
        await HandleAsync(Batch(done, api.TenantA, Event(done)));
        await HandleAsync(Batch(session, api.TenantA));
        Assert.Equal(0, await EventCountAsync(session));
        Assert.Equal(0, await EventCountAsync(done));
    }

    [Fact]
    public async Task The_final_batch_after_completion_is_kept_and_null_events_are_skipped()
    {
        var session = await NewSessionAsync("completed", DateTimeOffset.UtcNow.AddMinutes(-1));
        await HandleAsync(Batch(session, api.TenantA, Event(session), null!, Event(session)));
        Assert.Equal(2, await EventCountAsync(session));
    }

    [Fact]
    public void A_short_signing_key_is_refused()
    {
        Assert.ThrowsAny<ArgumentException>(() => WorkerTokens.Validation("too-short"));
    }
}
