using System.Net;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Shared.Storage;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PrivacyApiTests(ApiFixture api)
{
    private async Task<Guid> SessionForAsync(string email)
    {
        var client = api.Anonymous();
        client.DefaultRequestHeaders.Add("X-Widget-Key", ApiFixture.WidgetKeyA);
        client.DefaultRequestHeaders.Add("Origin", ApiFixture.OriginA);
        var created = await ApiAssert.Ok(await client.PostJson("/v1/sessions", new
        {
            app_id = DevSeeder.FixtureAppId, channel = "widget", visitor = new { name = "Del", email },
        }), HttpStatusCode.Created);
        return created.GetProperty("session_id").GetGuid();
    }

    [Fact]
    public async Task Owner_exports_and_admin_deletes_a_visitor()
    {
        var session = await SessionForAsync("Forget.Me@Acme.test");
        var export = await ApiAssert.Ok(await api.Client(R.Owner).GetAsync(new Uri("/v1/privacy/export-visitor?email=forget.me@acme.test", UriKind.Relative)));
        Assert.Single(export.GetProperty("visitors").EnumerateArray());
        Assert.Single(export.GetProperty("sessions").EnumerateArray());
        Assert.NotEmpty(export.GetProperty("events").EnumerateArray());

        var deleted = await ApiAssert.Ok(await api.Client(R.Admin).PostJson("/v1/privacy/delete-visitor", new { email = "FORGET.me@acme.test" }),
            HttpStatusCode.Accepted);
        Assert.Equal(1, deleted.GetProperty("visitors").GetInt32());

        await using var db = api.DbA();
        Assert.False(await db.Visitors.AnyAsync(v => v.Email == "forget.me@acme.test"));
        Assert.False(await db.SessionEvents.AnyAsync(e => e.SessionId == session));
        Assert.Null((await db.Sessions.SingleAsync(s => s.Id == session)).VisitorId);
        var audit = await db.AuditLog.Where(a => a.Action == "privacy.delete_visitor").ToListAsync();
        Assert.NotEmpty(audit);
        Assert.DoesNotContain(audit, a => a.After != null && a.After.RootElement.GetRawText().Contains("forget", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Privacy_endpoints_check_roles_input_and_tenant()
    {
        await ApiAssert.Forbidden(await api.Client(R.Admin).GetAsync(new Uri("/v1/privacy/export-visitor?email=a@b.test", UriKind.Relative)));
        await ApiAssert.Forbidden(await api.Client(R.Editor).PostJson("/v1/privacy/delete-visitor", new { email = "a@b.test" }));
        await ApiAssert.Invalid(await api.Client(R.Admin).PostJson("/v1/privacy/delete-visitor", new { email = "nope" }), "email");
        await ApiAssert.Invalid(await api.Client(R.Owner).GetAsync(new Uri("/v1/privacy/export-visitor", UriKind.Relative)), "email");

        await SessionForAsync("kept@acme.test");
        var otherTenant = await ApiAssert.Ok(await api.Client(R.Admin, api.TenantB).PostJson("/v1/privacy/delete-visitor",
            new { email = "kept@acme.test" }), HttpStatusCode.Accepted);
        Assert.Equal(0, otherTenant.GetProperty("visitors").GetInt32());
        var stillThere = await ApiAssert.Ok(await api.Client(R.Owner).GetAsync(new Uri("/v1/privacy/export-visitor?email=kept@acme.test", UriKind.Relative)));
        Assert.Single(stillThere.GetProperty("visitors").EnumerateArray());
    }

    private string SessionFolderOnDisk(Guid session) =>
        Path.Combine(api.ObjectRoot, "sessions", ObjectKeys.SessionFolder(api.TenantA, session).TrimEnd('/'));

    [Fact]
    public async Task Delete_removes_the_visitors_session_artefacts_and_refs_and_is_repeatable()
    {
        var session = await SessionForAsync("artefacts@acme.test");
        var folder = SessionFolderOnDisk(session);
        Directory.CreateDirectory(Path.Combine(folder, "screens"));
        await File.WriteAllTextAsync(Path.Combine(folder, "transcript.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(folder, "screens", "1.jpg"), "x");
        await using (var db = api.DbA())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE core.sessions SET transcript_ref = {ObjectKeys.SessionFolder(api.TenantA, session) + "transcript.json"} WHERE id = {session}");
        }

        var first = await api.Client(R.Admin).PostJson("/v1/privacy/delete-visitor", new { email = "artefacts@acme.test" });
        var second = await api.Client(R.Admin).PostJson("/v1/privacy/delete-visitor", new { email = "artefacts@acme.test" });

        Assert.Equal(1, (await ApiAssert.Ok(first, HttpStatusCode.Accepted)).GetProperty("visitors").GetInt32());
        Assert.Equal(0, (await ApiAssert.Ok(second, HttpStatusCode.Accepted)).GetProperty("visitors").GetInt32());
        Assert.False(Directory.Exists(folder));
        await using var check = api.DbA();
        Assert.Null((await check.Sessions.SingleAsync(s => s.Id == session)).TranscriptRef);
        var audit = await check.AuditLog.Where(a => a.Action == "privacy.delete_visitor").ToListAsync();
        Assert.Contains(audit, a => a.After != null && a.After.RootElement.GetProperty("artefacts").GetInt32() == 2);
    }

    [Fact]
    public async Task A_failing_object_store_changes_nothing_and_answers_503()
    {
        var session = await SessionForAsync("storage.down@acme.test");
        var failing = new InMemoryObjectStore { FailOn = session.ToString("D") };
        using var factory = api.Factory.WithWebHostBuilder(web => web.ConfigureTestServices(services =>
            services.AddKeyedSingleton<IObjectStore>(ObjectBuckets.Sessions, failing)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = api.Client(R.Admin).DefaultRequestHeaders.Authorization;

        var response = await client.PostJson("/v1/privacy/delete-visitor", new { email = "storage.down@acme.test" });

        await ApiAssert.Problem(response, HttpStatusCode.ServiceUnavailable, "storage_unavailable");
        Assert.NotNull(response.Headers.RetryAfter);
        await using var db = api.DbA();
        Assert.NotNull((await db.Sessions.SingleAsync(s => s.Id == session)).VisitorId);
        Assert.True(await db.Visitors.AnyAsync(v => v.Email == "storage.down@acme.test"));
    }
}
