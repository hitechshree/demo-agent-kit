using System.Net;
using System.Net.Http.Headers;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Shared.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Task 2.3: the meeting worker writes <c>meetings.participants</c> through Core.Api (ADR 0038).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class WorkerMeetingApiTests(ApiFixture api)
{
    private const string Path = "/internal/v1/worker/meeting/participants";
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    private sealed record ParticipantRow(string ProviderParticipantId, string DisplayName, string? Email, bool IsHost,
        DateTimeOffset FirstSeenAt, int TalkTimeS);

    private static string WorkerToken(Guid session, Guid tenant) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = WorkerTokens.Issuer,
            Audience = WorkerTokens.Audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "w-test", ["session_id"] = session.ToString(), ["tenant_id"] = tenant.ToString(), ["scope"] = "worker",
            },
            SigningCredentials = new SigningCredentials(WorkerTokens.SigningKey(ApiFixture.WorkerKey), SecurityAlgorithms.HmacSha256),
        });

    private HttpClient Worker(Guid session, Guid tenant)
    {
        var client = api.Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", WorkerToken(session, tenant));
        return client;
    }

    private async Task<Guid> NewSessionAsync(string channel = "meeting", string status = "live")
    {
        var id = Guid.CreateVersion7();
        await using var db = api.DbA();
        var map = await db.ProductMaps.Where(m => m.AppId == DevSeeder.FixtureAppId && m.Status == "published")
            .OrderByDescending(m => m.Version).FirstAsync();
        var persona = await db.Personas.OrderBy(p => p.CreatedAt).FirstAsync();
        db.Sessions.Add(new DemoAgent.Core.Api.Data.Entities.Session
        {
            Id = id, TenantId = api.TenantA, AppId = DevSeeder.FixtureAppId, PersonaId = persona.Id, MapVersionId = map.Id,
            Channel = channel, Status = status, Region = "in", WorkerId = "w-test",
            EndedAt = status == "completed" ? DateTimeOffset.UtcNow : null,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<List<(string Id, string Name, string? Email, bool Host, DateTimeOffset First, int Talk)>> RowsAsync(Guid session)
    {
        await using var db = api.DbA();
        var rows = await db.Database.SqlQuery<ParticipantRowSql>($"""
            SELECT provider_participant_id AS "Id", display_name AS "Name", email::text AS "Email", is_host AS "Host",
                   first_seen_at AS "First", talk_time_s AS "Talk"
            FROM meetings.participants WHERE session_id = {session} ORDER BY provider_participant_id
            """).ToListAsync();
        return [.. rows.Select(r => (r.Id, r.Name, r.Email, r.Host, r.First, r.Talk))];
    }

    private static object Body(params ParticipantRow[] rows) => new { participants = rows };

    [Fact]
    public async Task Worker_upserts_participants_and_talk_time_only_grows()
    {
        var session = await NewSessionAsync();
        var client = Worker(session, api.TenantA);
        await ApiAssert.Ok(await client.PutJson(Path, Body(
            new ParticipantRow("100", "Priya", "Priya@Acme.com", true, T0, 30),
            new ParticipantRow("200", "Tom", "not-an-email", false, T0.AddMinutes(1), 5))), HttpStatusCode.NoContent);
        await ApiAssert.Ok(await client.PutJson(Path, Body(
            new ParticipantRow("100", "Priya S", null, false, T0.AddMinutes(5), 12))), HttpStatusCode.NoContent);

        var rows = await RowsAsync(session);
        Assert.Equal(2, rows.Count);
        Assert.Equal(("100", "Priya S", "Priya@Acme.com", true, T0, 30), rows[0]);
        Assert.Equal(("200", "Tom", (string?)null, false, T0.AddMinutes(1), 5), rows[1]);
    }

    [Fact]
    public async Task Rejects_other_tenants_sessions_non_meetings_ended_sessions_and_bad_bodies()
    {
        var meeting = await NewSessionAsync();
        await ApiAssert.NotFound(await Worker(meeting, api.TenantB).PutJson(Path, Body()));
        var widget = await NewSessionAsync(channel: "widget");
        await ApiAssert.Problem(await Worker(widget, api.TenantA).PutJson(Path, Body()), HttpStatusCode.Conflict, "conflict");
        var ended = await NewSessionAsync(status: "completed");
        await ApiAssert.Problem(await Worker(ended, api.TenantA).PutJson(Path, Body()), HttpStatusCode.Conflict, "conflict");

        var client = Worker(meeting, api.TenantA);
        await ApiAssert.Invalid(await client.PutJson(Path, new { }), "participants");
        await ApiAssert.Invalid(await client.PutJson(Path, Body(new ParticipantRow("", "A", null, false, T0, 0))),
            "participants.provider_participant_id");
        await ApiAssert.Invalid(await client.PutJson(Path, Body(new ParticipantRow("1", " ", null, false, T0, 0))),
            "participants.display_name");
        await ApiAssert.Invalid(await client.PutJson(Path, Body(new ParticipantRow("1", "A", null, false, T0, -1))),
            "participants.talk_time_s");
        await ApiAssert.Invalid(await client.PutJson(Path, Body(
            new ParticipantRow("1", "A", null, false, T0, 0), new ParticipantRow("1", "B", null, false, T0, 0))),
            "participants.provider_participant_id");
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Anonymous().PutJson(Path, Body())).StatusCode);
        Assert.Empty(await RowsAsync(meeting));
    }
}

/// <summary>Raw row shape for the participants query.</summary>
#pragma warning disable CA1812 // instantiated by EF Core
internal sealed record ParticipantRowSql(string Id, string Name, string? Email, bool Host, DateTimeOffset First, int Talk);
#pragma warning restore CA1812
