using System.Net.Http.Headers;
using System.Security.Claims;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Core.Api.Services;
using DemoAgent.IntegrationTests.Database;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace DemoAgent.IntegrationTests.Api;

/// <summary>
/// Core.Api in memory on a fresh migrated database: tenant A is the dev seed, tenant B a second tenant with its own
/// persona and app. Tokens are signed with a test key; everything else in the pipeline is production code.
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public const string Issuer = "https://idp.test";
    public const string Audience = "demoagent-api";
    public const string WidgetKeyA = "pk_test_aaaaaaaaaaaaaaaaaaaaaaaa";
    public const string WidgetKeyB = "pk_test_bbbbbbbbbbbbbbbbbbbbbbbb";
    public const string OriginA = "https://www.tenant-a.test";
    public const string WorkerKey = "integration-worker-signing-key-0123456789abcdef";

    // RS256 like a real IdP: Core.Api accepts asymmetric algorithms only.
    private static readonly RsaSecurityKey SigningKey = new(System.Security.Cryptography.RSA.Create(2048));
    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "da-api-" + Guid.NewGuid().ToString("N")[..8]);
    private WebApplicationFactory<Program>? _factory;

    public PostgresFixture Db { get; } = new();

    internal FakeServices Fakes { get; } = new();

#pragma warning disable CA1822 // instance members read naturally next to TenantB
    public Guid TenantA => DevSeeder.InternalTenantId;
#pragma warning restore CA1822

    public Guid TenantB { get; } = Guid.CreateVersion7();

    public Guid PersonaB { get; } = Guid.CreateVersion7();

    public Guid AppB { get; } = Guid.CreateVersion7();

    public string ObjectRoot => Path.Combine(_scratch, "objects");

    public string SecretPath => Path.Combine(_scratch, "vault.json");

    public WebApplicationFactory<Program> Factory => _factory ?? throw new InvalidOperationException("Not initialised.");

    public async Task InitializeAsync()
    {
        await Db.InitializeAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.UseSetting("DEPLOYMENT_ENVIRONMENT", "test");
            web.UseSetting("WIDGET_RATE_LIMIT_PER_HOUR", "100000");
            web.UseSetting("PLAN_CONCURRENT_SESSIONS", "starter=100000,internal=100000");
            web.UseSetting("VISITOR_CONCURRENT_SESSIONS", "100000");
            web.UseSetting("POSTGRES_CONNECTION", Db.ConnectionFor(Roles.App));
            web.UseSetting("POSTGRES_OPS_CONNECTION", Db.ConnectionFor(Roles.Ops));
            web.UseSetting("POSTGRES_MIGRATOR_CONNECTION", Db.ConnectionFor(Roles.Migrator));
            web.UseSetting("OIDC_AUTHORITY", "");
            web.UseSetting("OIDC_AUDIENCE", Audience);
            web.UseSetting("SECRET_STORE_PATH", SecretPath);
            web.UseSetting("OBJECT_STORE_PATH", ObjectRoot);
            web.UseSetting("PUBLIC_BASE_URL", "https://demo.test");
            web.UseSetting("WORKER_TOKEN_SIGNING_KEY", WorkerKey);
            web.UseSetting(DevSeeder.WidgetKeySetting, WidgetKeyA);
            web.ConfigureTestServices(services =>
            {
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, UseTestIssuer);
                services.AddSingleton<IWorkerAssigner>(Fakes);
                services.AddSingleton<ISessionControl>(Fakes);
                services.AddSingleton<IAgentJobs>(Fakes);
                services.AddSingleton<ITestJobDispatcher>(Fakes);
                services.AddSingleton<DemoAgent.Shared.Email.IEmailSender>(Fakes);
                services.AddSingleton<IIngestionQueue>(Fakes);
                services.AddSingleton<DemoAgent.Core.Api.Jobs.IJobNotifier>(Fakes);
                services.AddSingleton<DemoAgent.Core.Api.Decks.IDeckRenderQueue>(Fakes);
            });
        });

        using var scope = Factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<DevSeeder>().SeedAsync(default);
        await using (var a = Db.CreateDb(Roles.Ops, tenant: null))
        {
            await a.Database.ExecuteSqlRawAsync(
                "UPDATE core.tenants SET allowed_widget_origins = {0} WHERE id = {1}", new[] { OriginA }, TenantA);
        }

        await new TenantProvisioner(Db.Ops).EnsureAsync(new Tenant
        {
            Id = TenantB, Name = "Tenant B", Slug = "tenant-b-" + TenantB.ToString("N")[..6], WidgetKey = WidgetKeyB,
            AllowedWidgetOrigins = ["https://b.test"],
        }, default);
        await using var b = Db.CreateDb(Roles.App, TenantB);
        b.Personas.Add(new Persona
        {
            Id = PersonaB, TenantId = TenantB, Name = "Bo", DisplayTitle = "Guide",
            Voice = System.Text.Json.JsonDocument.Parse("{}"), QualificationFields = System.Text.Json.JsonDocument.Parse("[]"),
        });
        b.TargetApps.Add(new TargetApp
        {
            Id = AppB, TenantId = TenantB, Name = "B App", BaseUrl = "https://b.test",
            UrlAllowlist = ["https://b.test/**"], LoginMethod = "password", CredentialRef = $"tenant/{TenantB}/app/{AppB}/login",
        });
        await b.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await Db.DisposeAsync();
        if (Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    /// <summary>A client with a valid admin token for <paramref name="role"/> in tenant A (or <paramref name="tenant"/>).</summary>
    public HttpClient Client(string role, Guid? tenant = null, string? subject = null)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(role, tenant ?? TenantA, subject));
        return client;
    }

    /// <summary>A client without credentials (widget and link calls).</summary>
    public HttpClient Anonymous() => Factory.CreateClient();

    /// <summary>A client whose token carries <paramref name="extra"/> claims too (ops role, email).</summary>
    public HttpClient ClientWith(string role, Guid tenant, string subject, params Claim[] extra)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            Token(role, tenant, subject, extra: extra));
        return client;
    }

    public static string Token(string role, Guid tenant, string? subject = null, string audience = Audience,
        DateTime? expires = null, bool includeTenant = true, IEnumerable<Claim>? extra = null)
    {
        var claims = new List<Claim> { new("sub", subject ?? DevSeeder.OwnerUserId.ToString()), new("role", role) };
        claims.AddRange(extra ?? []);
        if (includeTenant)
        {
            claims.Add(new Claim("tenant_id", tenant.ToString()));
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Subject = new ClaimsIdentity(claims),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(15),
            NotBefore = (expires ?? DateTime.UtcNow.AddMinutes(15)).AddMinutes(-30),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.RsaSha256),
        });
    }

    /// <summary>Validates tokens from <see cref="Token"/> (test issuer and RSA key) instead of an OIDC authority.</summary>
    public static void UseTestIssuer(JwtBearerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Authority = null;
        options.TokenValidationParameters.ValidIssuer = Issuer;
        options.TokenValidationParameters.ValidAudience = Audience;
        options.TokenValidationParameters.IssuerSigningKey = SigningKey;
    }

    /// <summary>A DbContext for tenant A as the app role.</summary>
    public DemoAgentDb DbA() => Db.CreateDb(Roles.App, TenantA);
}

[CollectionDefinition(Name)]
public sealed class ApiTestGroup : ICollectionFixture<ApiFixture>
{
    public const string Name = "Api";
}
