using System.Text.Json;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Shared.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Seed;

/// <summary>
/// Dev seed data (02-database.md section 5): the internal tenant, its users, the fixture app with forbidden rules,
/// persona Ava, and a published product map with 5 playbooks. The tenant row is provisioned as ops; everything else
/// runs as the app role under RLS for the internal tenant. This is the one place outside a JWT or AssignSession that
/// sets a tenant (hard rule 7), and the <c>seed</c> command refuses to run outside local and dev (ADR 0011).
/// Idempotent: does nothing when the fixture app exists.
/// </summary>
internal sealed partial class DevSeeder(
    DemoAgentDb db, TenantContext tenant, TenantProvisioner tenants, IConfiguration configuration, ILogger<DevSeeder> logger)
{
    /// <summary>Configuration key of the internal tenant's publishable widget key (.env, generated).</summary>
    public const string WidgetKeySetting = "WIDGET_PUBLISHABLE_KEY";

    // Tenant and user ids match the fake IdP's seed users (infra/docker-compose.yml, fake-idp), so a dev login sees
    // this data: the token's tenant_id claim and subject are these values.
    public static readonly Guid InternalTenantId = new("00000000-0000-7000-8000-000000000001");
    public static readonly Guid OwnerUserId = new("00000000-0000-7000-8000-0000000000a1");
    public static readonly Guid AdminUserId = new("00000000-0000-7000-8000-0000000000a2");
    public static readonly Guid FixtureAppId = new("00000000-0000-7000-8000-000000000021");
    public static readonly Guid FixtureMapId = new("00000000-0000-7000-8000-000000000031");
    public static readonly Guid AvaPersonaId = new("00000000-0000-7000-8000-000000000041");
    public const string FixtureBaseUrl = "http://fixture-app:4000";

    /// <summary>Returns false when the seed was already applied.</summary>
    public async Task<bool> SeedAsync(CancellationToken ct)
    {
        tenant.Set(InternalTenantId);
        await tenants.EnsureAsync(InternalTenant(configuration[WidgetKeySetting]), ct).ConfigureAwait(false);
        if (await db.TargetApps.AnyAsync(a => a.Id == FixtureAppId, ct).ConfigureAwait(false))
        {
            LogAlreadySeeded();
            return false;
        }

        var seed = SeedFile.Load();
        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear(); // a retried attempt starts from nothing
            var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (tx.ConfigureAwait(false))
            {
                // No navigations are mapped, so parents are saved before children.
                db.Users.AddRange(SeedUser(OwnerUserId, "owner@local.test", "Local Owner", "owner"),
                    SeedUser(AdminUserId, "admin@local.test", "Local Admin", "admin"));
                db.TargetApps.Add(FixtureApp());
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                db.ProductMaps.Add(PublishedMap());
                db.ForbiddenRules.AddRange(ForbiddenRules());
                db.Personas.Add(Ava());
                db.Playbooks.AddRange(seed.Playbooks.Select(ToPlaybook));
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                db.MapPages.AddRange(seed.Pages.Select(ToPage));
                db.Features.AddRange(seed.Features.Select(ToFeature));
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
        LogSeeded(seed.Pages.Count, seed.Playbooks.Count);
        return true;
    }

    private static Tenant InternalTenant(string? widgetKey) => new()
    {
        Id = InternalTenantId,
        WidgetKey = string.IsNullOrWhiteSpace(widgetKey) ? null : widgetKey,
        Name = "Internal",
        Slug = "internal",
        Plan = "internal",
        AllowedWidgetOrigins = ["http://localhost:4200", "http://127.0.0.1:4200"],
    };

    private static User SeedUser(Guid id, string email, string name, string role) => new()
    {
        Id = id, TenantId = InternalTenantId, Email = email, DisplayName = name, Role = role,
        SsoSubject = id.ToString(),
    };

    private static TargetApp FixtureApp() => new()
    {
        Id = FixtureAppId,
        TenantId = InternalTenantId,
        Name = "Fixture App",
        BaseUrl = FixtureBaseUrl,
        UrlAllowlist = [FixtureBaseUrl + "/**"],
        LoginMethod = "password",
        CredentialRef = "dev/fixture/login",
        LoginScript = JsonDocument.Parse(
            $$"""{"login_url_globs":["{{FixtureBaseUrl}}/login**"],"home_marker":"Dashboard"}"""),
        ResetMethod = "http_hook",
        ResetHookUrl = FixtureBaseUrl + "/__reset",
        Status = "ready",
    };

    private static ProductMap PublishedMap() => new()
    {
        Id = FixtureMapId,
        TenantId = InternalTenantId,
        AppId = FixtureAppId,
        Version = 1,
        Status = "published",
        Source = "manual",
        Notes = "Dev seed (08-testing-evals.md).",
        CreatedBy = OwnerUserId,
        PublishedAt = DateTimeOffset.UtcNow,
    };

    private static IEnumerable<ForbiddenRule> ForbiddenRules()
    {
        yield return Rule("element", """{"role":"button","name_regex":"(?i)delete account"}""", "Never delete the demo account.");
        yield return Rule("url", """{"glob":"**/settings/billing**"}""", "Billing settings are off limits.");
        yield return Rule("request", """{"method":"DELETE","url_glob":"**"}""", "No destructive HTTP requests.");
    }

    private static ForbiddenRule Rule(string kind, string pattern, string reason) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = InternalTenantId,
        AppId = FixtureAppId,
        Kind = kind,
        Pattern = JsonDocument.Parse(pattern),
        Reason = reason,
    };

    private static Persona Ava() => new()
    {
        Id = AvaPersonaId,
        TenantId = InternalTenantId,
        Name = "Ava",
        DisplayTitle = "Ava from Fixture Co - AI demo",
        Voice = JsonDocument.Parse("""{"provider":"local","voice_id":"default","speed":1.0}"""),
        Languages = ["en", "hi"],
        DefaultLanguage = "en",
        QualificationFields = JsonDocument.Parse("""
            [
              {"key":"role","question":"What's your role?","required":true},
              {"key":"team_size","question":"How big is your team?","required":true},
              {"key":"current_tool","question":"What do you use today for this?","required":false},
              {"key":"timeline","question":"When are you hoping to have something in place?","required":false},
              {"key":"budget_authority","question":"Who else is involved in choosing a tool?","required":false}
            ]
            """),
        Greeting = "Hi, I'm Ava, an AI assistant. I can show you around the app. What would you like to see?",
        DisclosureText = JsonDocument.Parse(
            """{"en":"I'm an AI assistant. This conversation may be recorded.","hi":"मैं एक AI सहायक हूँ। यह बातचीत रिकॉर्ड की जा सकती है।"}"""),
    };

    private static Playbook ToPlaybook(SeedPlaybook p) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = InternalTenantId,
        AppId = FixtureAppId,
        Intent = p.Intent,
        TriggerPhrases = [.. p.TriggerPhrases],
        Steps = JsonDocument.Parse(p.Steps.ToJsonString()),
        SuccessCheck = JsonDocument.Parse(p.SuccessCheck.ToJsonString()),
        ParamsSchema = null,
        Status = "published",
    };

    private static MapPage ToPage(SeedPage p) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = InternalTenantId,
        MapId = FixtureMapId,
        PageKey = p.Key,
        UrlPattern = p.UrlPattern,
        Title = p.Title,
        Purpose = p.Purpose,
    };

    private static Feature ToFeature(SeedFeature f) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = InternalTenantId,
        MapId = FixtureMapId,
        Name = f.Name,
        Description = f.Description,
        TalkingPoints = [.. f.TalkingPoints],
        PageKeys = [.. f.PageKeys],
        Priority = f.Priority,
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "Seed already applied; nothing to do")]
    private partial void LogAlreadySeeded();

    [LoggerMessage(Level = LogLevel.Information, Message = "Seeded internal tenant: {Pages} pages, {Playbooks} playbooks")]
    private partial void LogSeeded(int pages, int playbooks);
}
