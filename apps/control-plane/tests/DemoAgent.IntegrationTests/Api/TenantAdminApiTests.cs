using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using DemoAgent.Core.Api.Auth;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Endpoints;
using DemoAgent.Core.Api.Jobs;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Shared.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using R = DemoAgent.Core.Api.Auth.Roles;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>Ops tenant API, user administration, app login hints and TOTP, test jobs (ADR 0041).</summary>
[Collection(ApiTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class TenantAdminApiTests(ApiFixture api)
{
    private const string OpsSubject = "ops-operator-1";
    private const string Totp = "JBSWY3DPEHPK3PXP";

    private HttpClient Ops() =>
        api.ClientWith(R.Viewer, api.TenantA, OpsSubject, new Claim(OpsAuth.Claim, OpsAuth.Value));

    private async Task<(Guid Tenant, string OwnerEmail)> NewTenantAsync()
    {
        var slug = "t-" + Guid.NewGuid().ToString("N")[..10];
        var email = $"owner-{slug}@acme.test";
        var created = await ApiAssert.Ok(await Ops().PostJson("/v1/ops/tenants", new
        {
            name = "Acme " + slug, slug, plan = "growth", region = "in", monthly_minutes_allowance = 500,
            owner_email = email, owner_display_name = "Olive Owner",
        }), HttpStatusCode.Created);
        Assert.True(created.GetProperty("invitation_email_sent").GetBoolean());
        var tenant = created.GetProperty("tenant");
        Assert.Equal("active", tenant.GetProperty("status").GetString());
        Assert.StartsWith("pk_live_", tenant.GetProperty("widget_key").GetString(), StringComparison.Ordinal);
        return (tenant.GetProperty("id").GetGuid(), email);
    }

    private HttpClient TenantUser(Guid tenant, string subject, string email, string role = R.Owner) =>
        api.ClientWith(role, tenant, subject, new Claim("email", email), new Claim("email_verified", "true"));

    [Fact]
    public async Task Ops_creates_a_tenant_with_an_invited_owner_who_binds_at_first_sign_in()
    {
        var (tenant, email) = await NewTenantAsync();
        Assert.Contains(api.Fakes.Emails, m => m.To.Contains(email));

        var subject = "idp|" + Guid.NewGuid().ToString("N");
        var me = await ApiAssert.Ok(await TenantUser(tenant, subject, email).GetAsync(new Uri("/v1/users/me", UriKind.Relative)));
        Assert.Equal("active", me.GetProperty("status").GetString());
        Assert.Equal("owner", me.GetProperty("role").GetString());

        var read = await ApiAssert.Ok(await Ops().GetAsync(new Uri($"/v1/ops/tenants/{tenant}", UriKind.Relative)));
        Assert.Equal("growth", read.GetProperty("plan").GetString());
        Assert.Equal(500, read.GetProperty("monthly_minutes_allowance").GetInt32());

        await using var db = api.Db.CreateDb(Database.Roles.App, tenant);
        var actions = await db.AuditLog.Select(a => a.Action).ToListAsync();
        Assert.Contains("tenant.created", actions);
        Assert.Contains("user.invited", actions);
        Assert.Contains("user.activated", actions);
    }

    [Fact]
    public async Task Me_refuses_to_bind_an_invitation_when_the_email_is_not_verified()
    {
        var (tenant, email) = await NewTenantAsync();
        var subject = "idp|" + Guid.NewGuid().ToString("N");
        await ApiAssert.Problem(await api.ClientWith(R.Owner, tenant, subject, new Claim("email", email))
            .GetAsync(new Uri("/v1/users/me", UriKind.Relative)), HttpStatusCode.Forbidden, "forbidden");
        await ApiAssert.Problem(await api.ClientWith(R.Owner, tenant, subject, new Claim("email", email), new Claim("email_verified", "false"))
            .GetAsync(new Uri("/v1/users/me", UriKind.Relative)), HttpStatusCode.Forbidden, "forbidden");

        await using var db = api.Db.CreateDb(Database.Roles.App, tenant);
        var owner = await db.Users.SingleAsync();
        Assert.Equal("invited", owner.Status);
        Assert.Null(owner.SsoSubject);
    }

    [Fact]
    public async Task Ops_routes_refuse_tenant_roles_and_unknown_tenants()
    {
        await ApiAssert.Forbidden(await api.Client(R.Owner).GetAsync(new Uri($"/v1/ops/tenants/{api.TenantA}", UriKind.Relative)));
        await ApiAssert.Forbidden(await api.Client(R.Owner).PostJson("/v1/ops/tenants", new { name = "x" }));
        await ApiAssert.NotFound(await Ops().GetAsync(new Uri($"/v1/ops/tenants/{Guid.CreateVersion7()}", UriKind.Relative)));
        await ApiAssert.Invalid(await Ops().PostJson("/v1/ops/tenants", new
        {
            name = "Bad", slug = "BAD SLUG", plan = "growth", owner_email = "o@acme.test", owner_display_name = "O",
        }), "slug");
        await ApiAssert.Invalid(await Ops().PutJson($"/v1/ops/tenants/{api.TenantB}/plan", new { plan = "gold" }), "plan");
    }

    [Fact]
    public async Task Suspending_blocks_the_tenant_and_reactivating_restores_it_with_audit()
    {
        var (tenant, email) = await NewTenantAsync();
        var owner = TenantUser(tenant, "idp|" + Guid.NewGuid().ToString("N"), email);
        await ApiAssert.Ok(await owner.GetAsync(new Uri("/v1/users/me", UriKind.Relative)));

        var plan = await ApiAssert.Ok(await Ops().PutJson($"/v1/ops/tenants/{tenant}/plan",
            new { plan = "enterprise", monthly_minutes_allowance = 9000, hard_stop_at_allowance = true }));
        Assert.Equal(9000, plan.GetProperty("monthly_minutes_allowance").GetInt32());
        Assert.Equal(9000, plan.GetProperty("effective_monthly_minutes_allowance").GetInt32());

        // ADR 0027: no own allowance = the plan's (enterprise 10000 by default); the hard stop is kept when omitted.
        var planDefault = await ApiAssert.Ok(await Ops().PutJson($"/v1/ops/tenants/{tenant}/plan", new { plan = "enterprise" }));
        Assert.Equal(JsonValueKind.Null, planDefault.GetProperty("monthly_minutes_allowance").ValueKind);
        Assert.Equal(10_000, planDefault.GetProperty("effective_monthly_minutes_allowance").GetInt32());
        Assert.True(planDefault.GetProperty("hard_stop_at_allowance").GetBoolean());

        var suspended = await ApiAssert.Ok(await Ops().PostJson($"/v1/ops/tenants/{tenant}/suspend", new { reason = "unpaid" }));
        Assert.Equal("suspended", suspended.GetProperty("status").GetString());
        var problem = await ApiAssert.Problem(await owner.GetAsync(new Uri("/v1/apps", UriKind.Relative)), HttpStatusCode.Forbidden, "forbidden");
        Assert.Contains("suspended", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await ApiAssert.Invalid(await Ops().PostJson($"/v1/ops/tenants/{tenant}/suspend", new { reason = "" }), "reason");

        var active = await ApiAssert.Ok(await Ops().PostAsync(new Uri($"/v1/ops/tenants/{tenant}/reactivate", UriKind.Relative), null));
        Assert.Equal("active", active.GetProperty("status").GetString());
        await ApiAssert.Ok(await owner.GetAsync(new Uri("/v1/apps", UriKind.Relative)));

        await using var db = api.Db.CreateDb(Database.Roles.App, tenant);
        var audit = await db.AuditLog.Where(a => a.Action == "tenant.suspended").SingleAsync();
        Assert.Contains(OpsSubject, audit.After!.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.True(await db.AuditLog.AnyAsync(a => a.Action == "tenant.plan_changed"));
    }

    [Fact]
    public async Task Suspended_tenant_cannot_start_widget_sessions()
    {
        var (tenant, _) = await NewTenantAsync();
        await ApiAssert.Ok(await Ops().PostJson($"/v1/ops/tenants/{tenant}/suspend", new { reason = "abuse" }));
        string key;
        await using (var db = api.Db.CreateDb(Database.Roles.App, tenant))
        {
            key = (await db.Tenants.SingleAsync()).WidgetKey!;
        }

        var client = api.Anonymous();
        client.DefaultRequestHeaders.Add("X-Widget-Key", key);
        var response = await client.PostAsJsonAsync("/v1/sessions", new { app_id = Guid.CreateVersion7(), channel = "widget" },
            ApiAssert.Snake);
        Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound,
            $"Unexpected {(int)response.StatusCode}");
    }

    [Fact]
    public async Task Owners_invite_change_roles_and_remove_users_and_the_last_owner_stays()
    {
        var (tenant, ownerEmail) = await NewTenantAsync();
        var ownerSubject = "idp|" + Guid.NewGuid().ToString("N");
        var owner = TenantUser(tenant, ownerSubject, ownerEmail);
        var me = await ApiAssert.Ok(await owner.GetAsync(new Uri("/v1/users/me", UriKind.Relative)));
        var ownerId = me.GetProperty("id").GetGuid();

        var invited = await ApiAssert.Ok(await owner.PostJson("/v1/users/invitations",
            new { email = "ed@acme.test", display_name = "Ed", role = "admin" }), HttpStatusCode.Created);
        var edId = invited.GetProperty("user").GetProperty("id").GetGuid();
        Assert.Equal("invited", invited.GetProperty("user").GetProperty("status").GetString());
        await ApiAssert.Problem(await owner.PostJson("/v1/users/invitations",
            new { email = "ED@acme.test", display_name = "Ed", role = "admin" }), HttpStatusCode.Conflict, "conflict");
        await ApiAssert.Invalid(await owner.PostJson("/v1/users/invitations",
            new { email = "x@acme.test", display_name = "X", role = "root" }), "role");

        // Ed signs in with an admin token, then is demoted: the user row caps the token's role at once.
        var edSubject = "idp|" + Guid.NewGuid().ToString("N");
        var ed = TenantUser(tenant, edSubject, "ed@acme.test", R.Admin);
        await ApiAssert.Ok(await ed.GetAsync(new Uri("/v1/users/me", UriKind.Relative)));
        var list = await ApiAssert.Ok(await ed.GetAsync(new Uri("/v1/users", UriKind.Relative)));
        Assert.Equal(2, list.GetArrayLength());
        await ApiAssert.Forbidden(await ed.PostJson("/v1/users/invitations", new { email = "y@acme.test", display_name = "Y", role = "viewer" }));
        await ApiAssert.Ok(await owner.PutJson($"/v1/users/{edId}/role", new { role = "viewer" }));
        await ApiAssert.Forbidden(await ed.GetAsync(new Uri("/v1/users", UriKind.Relative)));

        await ApiAssert.Problem(await owner.PutJson($"/v1/users/{ownerId}/role", new { role = "admin" }), HttpStatusCode.Conflict, "conflict");
        await ApiAssert.Problem(await owner.DeleteAsync(new Uri($"/v1/users/{ownerId}", UriKind.Relative)), HttpStatusCode.Conflict, "conflict");

        await ApiAssert.Ok(await owner.DeleteAsync(new Uri($"/v1/users/{edId}", UriKind.Relative)), HttpStatusCode.NoContent);
        var refused = await ApiAssert.Problem(await ed.GetAsync(new Uri("/v1/apps", UriKind.Relative)), HttpStatusCode.Forbidden, "forbidden");
        Assert.Contains("removed", refused.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await ApiAssert.NotFound(await owner.DeleteAsync(new Uri($"/v1/users/{edId}", UriKind.Relative)));

        // Invited again: starts over as an invitation.
        var again = await ApiAssert.Ok(await owner.PostJson("/v1/users/invitations",
            new { email = "ed@acme.test", display_name = "Ed again", role = "editor" }), HttpStatusCode.Created);
        Assert.Equal(edId, again.GetProperty("user").GetProperty("id").GetGuid());

        await using var db = api.Db.CreateDb(Database.Roles.App, tenant);
        var actions = await db.AuditLog.Where(a => a.EntityId == edId).Select(a => a.Action).ToListAsync();
        Assert.Contains("user.role_changed", actions);
        Assert.Contains("user.removed", actions);
        await ApiAssert.NotFound(await api.ClientWith(R.Viewer, tenant, "nobody", new Claim("email", "nobody@acme.test"))
            .GetAsync(new Uri("/v1/users/me", UriKind.Relative)));
    }

    [Fact]
    public async Task App_login_hints_and_totp_are_editable_and_totp_only_reaches_the_secret_store()
    {
        var admin = api.Client(R.Admin);
        var app = AppApiTests.NewApp("Hints");
        var created = await ApiAssert.Ok(await admin.PostJson("/v1/apps", app), HttpStatusCode.Created);
        var id = created.GetProperty("id").GetGuid();
        Assert.Empty(created.GetProperty("login_url_globs").EnumerateArray());

        var updated = await ApiAssert.Ok(await admin.PutJson($"/v1/apps/{id}", new
        {
            name = "Hints", base_url = "https://crm.example.com", url_allowlist = new[] { "https://crm.example.com/**" },
            login_method = "password", login_url_globs = new[] { "https://crm.example.com/login**" }, home_marker = "Dashboard",
        }));
        Assert.Equal("https://crm.example.com/login**", updated.GetProperty("login_url_globs")[0].GetString());
        Assert.Equal("Dashboard", updated.GetProperty("home_marker").GetString());
        await ApiAssert.Invalid(await admin.PutJson($"/v1/apps/{id}", new
        {
            name = "Hints", base_url = "https://crm.example.com", url_allowlist = new[] { "https://crm.example.com/**" },
            login_method = "password", home_marker = "bad\nmarker",
        }), "home_marker");

        await ApiAssert.Problem(await admin.PutJson($"/v1/apps/{id}/credentials/totp", new { totp_secret = Totp }),
            HttpStatusCode.Conflict, "conflict");
        await ApiAssert.Ok(await admin.PutJson($"/v1/apps/{id}/credentials", new { username = "demo@acme.test", password = "pw-1" }),
            HttpStatusCode.NoContent);
        await ApiAssert.Invalid(await admin.PutJson($"/v1/apps/{id}/credentials/totp", new { totp_secret = "not base32!" }), "totp_secret");
        await ApiAssert.Ok(await admin.PutJson($"/v1/apps/{id}/credentials/totp", new { totp_secret = "jbsw y3dp ehpk 3pxp" }),
            HttpStatusCode.NoContent);
        var read = await ApiAssert.Ok(await admin.GetAsync(new Uri($"/v1/apps/{id}", UriKind.Relative)));
        Assert.True(read.GetProperty("has_totp").GetBoolean());
        Assert.DoesNotContain(Totp, read.GetRawText(), StringComparison.Ordinal);
        var vault = await File.ReadAllTextAsync(api.SecretPath);
        Assert.Contains(Totp, vault, StringComparison.Ordinal);
        Assert.Contains("pw-1", vault, StringComparison.Ordinal); // the password was kept

        await ApiAssert.Ok(await admin.PutJson($"/v1/apps/{id}/credentials/totp", new { totp_secret = (string?)null }),
            HttpStatusCode.NoContent);
        Assert.False((await ApiAssert.Ok(await admin.GetAsync(new Uri($"/v1/apps/{id}", UriKind.Relative))))
            .GetProperty("has_totp").GetBoolean());
        await ApiAssert.Forbidden(await api.Client(R.Editor).PutJson($"/v1/apps/{id}/credentials/totp", new { totp_secret = Totp }));

        await using var db = api.DbA();
        Assert.True(await db.AuditLog.AnyAsync(a => a.Action == "app.credentials.totp_set" && a.EntityId == id && a.After == null));
    }

    [Fact]
    public async Task Test_login_job_gets_the_worker_result_by_polling()
    {
        var id = (await ApiAssert.Ok(await api.Client(R.Admin).PostJson("/v1/apps", AppApiTests.NewApp("Polled")),
            HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var started = await ApiAssert.Ok(await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{id}/test-login", UriKind.Relative), null),
            HttpStatusCode.Accepted);
        var jobId = started.GetProperty("job_id").GetGuid();
        TestJobRequest_Spec_has_no_secret(jobId);
        await ApiAssert.Problem(await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{id}/test-login", UriKind.Relative), null),
            HttpStatusCode.Conflict, "conflict");

        var worker = WorkerClient(JobToken(jobId, api.TenantA));
        var reported = await worker.PostAsJsonAsync(WorkerJobEndpoints.ResultPath,
            new { ok = false, message = "Login failed: still on the login page after submitting", failed_step = (int?)null }, ApiAssert.Snake);
        Assert.Equal(HttpStatusCode.NoContent, reported.StatusCode);

        var job = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/jobs/{jobId}", UriKind.Relative)));
        Assert.Equal("failed", job.GetProperty("status").GetString());
        Assert.False(job.GetProperty("result").GetProperty("report").GetProperty("ok").GetBoolean());

        // Another tenant's job token cannot touch this job; a session token cannot report at all.
        var other = await WorkerClient(JobToken(jobId, api.TenantB)).PostAsJsonAsync(WorkerJobEndpoints.ResultPath,
            new { ok = true, message = "x" }, ApiAssert.Snake);
        Assert.Equal(HttpStatusCode.NoContent, other.StatusCode);
        Assert.Equal("failed", (await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/jobs/{jobId}", UriKind.Relative))))
            .GetProperty("status").GetString());
        var admin = await api.Client(R.Admin).PostAsJsonAsync(WorkerJobEndpoints.ResultPath, new { ok = true, message = "x" }, ApiAssert.Snake);
        Assert.Equal(HttpStatusCode.Unauthorized, admin.StatusCode);
    }

    private void TestJobRequest_Spec_has_no_secret(Guid jobId)
    {
        var request = api.Fakes.TestJobs.Single(r => r.JobId == jobId);
        Assert.Equal("test_login", request.Kind);
        Assert.Equal("in", request.Region);
        var spec = request.Spec.GetRawText();
        Assert.Contains("credential_ref", spec, StringComparison.Ordinal);
        Assert.DoesNotContain("password", spec, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Test_jobs_answer_503_without_a_worker_and_stale_jobs_expire()
    {
        var id = (await ApiAssert.Ok(await api.Client(R.Admin).PostJson("/v1/apps", AppApiTests.NewApp("No worker")),
            HttpStatusCode.Created)).GetProperty("id").GetGuid();
        api.Fakes.WorkerReady = false;
        try
        {
            var response = await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{id}/test-login", UriKind.Relative), null);
            var problem = await ApiAssert.Problem(response, HttpStatusCode.ServiceUnavailable, "no_capacity");
            Assert.Contains("no worker", problem.GetProperty("detail").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("5", response.Headers.RetryAfter?.ToString());
        }
        finally
        {
            api.Fakes.WorkerReady = true;
        }

        await using (var db = api.DbA())
        {
            Assert.Equal(TestJobs.NoWorkerError, (await db.Jobs.SingleAsync(j => j.AppId == id)).Error);
        }

        // A running job older than the timeout is failed when read, and a new test can start.
        var started = await ApiAssert.Ok(await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{id}/test-login", UriKind.Relative), null),
            HttpStatusCode.Accepted);
        var jobId = started.GetProperty("job_id").GetGuid();
        await using (var db = api.DbA())
        {
            await db.Jobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(u => u.SetProperty(j => j.CreatedAt,
                DateTimeOffset.UtcNow - TestJobs.Timeout - TimeSpan.FromMinutes(1)));
        }

        var job = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/jobs/{jobId}", UriKind.Relative)));
        Assert.Equal("failed", job.GetProperty("status").GetString());
        Assert.Equal(TestJobs.TimeoutError, job.GetProperty("error").GetString());
        await ApiAssert.Ok(await api.Client(R.Admin).PostAsync(new Uri($"/v1/apps/{id}/test-login", UriKind.Relative), null),
            HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Playbook_test_sends_the_playbook_and_succeeds_on_a_good_report()
    {
        await using var db = api.DbA();
        var playbook = await db.Playbooks.AsNoTracking().FirstAsync(p => p.AppId == DevSeeder.FixtureAppId);
        var started = await ApiAssert.Ok(await api.Client(R.Editor)
            .PostAsync(new Uri($"/v1/apps/{DevSeeder.FixtureAppId}/playbooks/{playbook.Id}/test", UriKind.Relative), null),
            HttpStatusCode.Accepted);
        var jobId = started.GetProperty("job_id").GetGuid();
        var spec = api.Fakes.TestJobs.Single(r => r.JobId == jobId).Spec;
        Assert.Equal(playbook.Intent, spec.GetProperty("playbook").GetProperty("intent").GetString());
        Assert.True(spec.GetProperty("forbidden_rules").GetArrayLength() > 0);

        var reported = await WorkerClient(JobToken(jobId, api.TenantA)).PostAsJsonAsync(WorkerJobEndpoints.ResultPath,
            new { ok = true, message = "Playbook passed." }, ApiAssert.Snake);
        Assert.Equal(HttpStatusCode.NoContent, reported.StatusCode);
        var job = await ApiAssert.Ok(await api.Client(R.Viewer).GetAsync(new Uri($"/v1/jobs/{jobId}", UriKind.Relative)));
        Assert.Equal("succeeded", job.GetProperty("status").GetString());
        Assert.Equal("test_playbook", job.GetProperty("kind").GetString());
    }

    private HttpClient WorkerClient(string token)
    {
        var client = api.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string JobToken(Guid job, Guid tenant) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = WorkerTokens.Issuer,
            Audience = WorkerTokens.Audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "w-test", [WorkerTokens.JobClaim] = job.ToString(), [WorkerTokens.TenantClaim] = tenant.ToString(),
                [WorkerTokens.ScopeClaim] = WorkerTokens.Scope,
            },
            SigningCredentials = new SigningCredentials(WorkerTokens.SigningKey(ApiFixture.WorkerKey), SecurityAlgorithms.HmacSha256),
        });
}
