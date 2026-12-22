using System.Security.Claims;
using System.Text.Json;
using DemoAgent.Core.Api.Audit;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.UnitTests.Audit;

/// <summary>Config-change audit (ADR 0045) on an offline context: no database is touched before SaveChanges.</summary>
public sealed class ConfigChangeCollectorTests
{
    private const string Secret = "SECRET-VALUE-123";
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid Actor = Guid.CreateVersion7();
    private static readonly DateTimeOffset At = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    private static DemoAgentDb OfflineDb(params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors)
    {
        // Port 1: nothing listens, so a save that reaches the database fails fast.
        var dataSource = DatabaseRegistration.CreateDataSource("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=2");
        var builder = new DbContextOptionsBuilder<DemoAgentDb>();
        DatabaseRegistration.Configure(builder, dataSource).AddInterceptors(interceptors);
        return new DemoAgentDb(builder.Options);
    }

    private static IReadOnlyList<AuditLogEntry> Collect(DemoAgentDb db)
    {
        db.ChangeTracker.DetectChanges();
        return ConfigChangeCollector.Collect(db.ChangeTracker.Entries().ToList(), Actor, "iphash", At);
    }

    private static string Json(AuditLogEntry entry) =>
        (entry.Before?.RootElement.GetRawText() ?? "") + (entry.After?.RootElement.GetRawText() ?? "");

    private static TargetApp App(Guid? id = null, string name = "CRM") => new()
    {
        Id = id ?? Guid.CreateVersion7(), TenantId = Tenant, Name = name, BaseUrl = "https://crm.test",
        UrlAllowlist = ["https://crm.test/**"], LoginMethod = "password", CredentialRef = "tenant/x/" + Secret,
        ResetHookUrl = "https://crm.test/reset?token=" + Secret,
    };

    private static Persona Persona(Guid id, string name) => new()
    {
        Id = id, TenantId = Tenant, Name = name, DisplayTitle = "Guide", Voice = JsonDocument.Parse("{\"api_key\":\"" + Secret + "\"}"),
        QualificationFields = JsonDocument.Parse("[]"),
    };

    [Fact]
    public void Created_entity_has_every_field_after_and_secrets_redacted()
    {
        using var db = OfflineDb();
        var app = App();
        db.TargetApps.Add(app);
        var entry = Assert.Single(Collect(db));
        Assert.Equal("target_app.created", entry.Action);
        Assert.Equal("target_app", entry.EntityType);
        Assert.Equal(app.Id, entry.EntityId);
        Assert.Equal(Tenant, entry.TenantId);
        Assert.Equal(Actor, entry.ActorUserId);
        Assert.Equal("iphash", entry.IpHash);
        Assert.Equal(At, entry.At);
        Assert.Null(entry.Before);
        var after = entry.After!.RootElement;
        Assert.Equal("CRM", after.GetProperty("name").GetString());
        Assert.Equal(AuditRedactor.Redacted, after.GetProperty("credential_ref").GetString());
        Assert.False(after.TryGetProperty("tenant_id", out _));
        Assert.False(after.TryGetProperty("id", out _));
        Assert.DoesNotContain(Secret, Json(entry), StringComparison.Ordinal);
    }

    [Fact]
    public void Update_lists_only_changed_fields_and_a_secret_change_without_values()
    {
        using var db = OfflineDb();
        var id = Guid.CreateVersion7();
        var existing = App(id);
        db.TargetApps.Attach(existing);
        var changed = App(id, "CRM 2");
        db.Entry(existing).CurrentValues.SetValues(new TargetApp
        {
            Id = id, TenantId = Tenant, Name = "CRM 2", BaseUrl = changed.BaseUrl, UrlAllowlist = ["https://crm.test/**"],
            LoginMethod = "password", CredentialRef = "tenant/x/OTHER-" + Secret, ResetHookUrl = changed.ResetHookUrl,
            CreatedAt = existing.CreatedAt, UpdatedAt = existing.UpdatedAt,
        });
        var entry = Assert.Single(Collect(db));
        Assert.Equal("target_app.updated", entry.Action);
        var before = entry.Before!.RootElement;
        var after = entry.After!.RootElement;
        Assert.Equal("CRM", before.GetProperty("name").GetString());
        Assert.Equal("CRM 2", after.GetProperty("name").GetString());
        Assert.Equal(AuditRedactor.Redacted, after.GetProperty("credential_ref").GetString());
        Assert.False(after.TryGetProperty("base_url", out _));
        Assert.False(after.TryGetProperty("url_allowlist", out _));
        Assert.DoesNotContain(Secret, Json(entry), StringComparison.Ordinal);
    }

    [Fact]
    public void Deleted_entity_has_every_field_before()
    {
        using var db = OfflineDb();
        var persona = Persona(Guid.CreateVersion7(), "Ava");
        db.Personas.Attach(persona);
        db.Personas.Remove(persona);
        var entry = Assert.Single(Collect(db));
        Assert.Equal("persona.deleted", entry.Action);
        Assert.Null(entry.After);
        Assert.Equal("Ava", entry.Before!.RootElement.GetProperty("name").GetString());
        Assert.Equal(AuditRedactor.Redacted, entry.Before.RootElement.GetProperty("voice").GetProperty("api_key").GetString());
    }

    [Fact]
    public void Changes_to_ignored_fields_and_runtime_data_are_not_audited()
    {
        using var db = OfflineDb();
        var source = new KnowledgeSource { Id = Guid.CreateVersion7(), TenantId = Tenant, Type = "url", Uri = "https://docs.test" };
        db.KnowledgeSources.Attach(source);
        db.Entry(source).Property(s => s.Status).CurrentValue = "ready";
        db.Entry(source).Property(s => s.ChunkCount).CurrentValue = 12;
        db.Visitors.Add(new Visitor { Id = Guid.CreateVersion7(), TenantId = Tenant, Email = "v@acme.test" });
        Assert.Empty(Collect(db));
    }

    [Fact]
    public void An_explicit_entry_for_the_same_entity_wins()
    {
        using var db = OfflineDb();
        var rule = new ForbiddenRule
        {
            Id = Guid.CreateVersion7(), TenantId = Tenant, AppId = Guid.CreateVersion7(), Kind = "url",
            Pattern = JsonDocument.Parse("{}"), Reason = "billing",
        };
        db.ForbiddenRules.Add(rule);
        db.AuditLog.Add(new AuditLogEntry
        {
            Id = Guid.CreateVersion7(), TenantId = Tenant, Action = "forbidden_rule.create", EntityType = "forbidden_rule", EntityId = rule.Id,
        });
        Assert.Empty(Collect(db));
    }

    /// <summary>Tenant-admin endpoints (ADR 0041) write semantic entries; the interceptor adds no generic duplicate.</summary>
    [Fact]
    public void Tenant_admin_entries_for_settings_and_users_win_over_generic_ones()
    {
        using var db = OfflineDb();
        var tenant = new Tenant { Id = Tenant, Name = "Acme", Slug = "acme" };
        db.Tenants.Attach(tenant);
        db.Entry(tenant).Property(t => t.Name).CurrentValue = "Acme 2";
        var user = new User { Id = Guid.CreateVersion7(), TenantId = Tenant, Email = "a@acme.test", DisplayName = "A", Role = "viewer" };
        db.Users.Attach(user);
        db.Entry(user).Property(u => u.Role).CurrentValue = "editor";
        foreach (var (action, type, id) in new[] { ("tenant.settings.update", "tenant", Tenant), ("user.role_changed", "user", user.Id) })
        {
            db.AuditLog.Add(new AuditLogEntry
            {
                Id = Guid.CreateVersion7(), TenantId = Tenant, Action = action, EntityType = type, EntityId = id,
            });
        }

        Assert.Empty(Collect(db));
    }

    [Fact]
    public void Deck_upload_is_audited_and_render_status_is_not()
    {
        using var db = OfflineDb();
        var deck = new Deck
        {
            Id = Guid.CreateVersion7(), TenantId = Tenant, Title = "Pitch", SourceKey = "decks/x.pdf", SourceType = "pdf",
        };
        db.Decks.Add(deck);
        var created = Assert.Single(Collect(db));
        Assert.Equal("deck.created", created.Action);
        Assert.Equal("Pitch", created.After!.RootElement.GetProperty("title").GetString());

        db.ChangeTracker.AcceptAllChanges();
        db.Entry(deck).Property(d => d.Status).CurrentValue = "ready";
        db.Entry(deck).Property(d => d.SlideCount).CurrentValue = 12;
        Assert.Empty(Collect(db));
    }

    [Fact]
    public void Map_pages_and_features_are_summarised_by_key_in_the_map_entry()
    {
        using var db = OfflineDb();
        var mapId = Guid.CreateVersion7();
        MapPage Page(string key, string title) => new()
        {
            Id = Guid.CreateVersion7(), TenantId = Tenant, MapId = mapId, PageKey = key, UrlPattern = "/" + key, Title = title, Purpose = "p",
        };
        var kept = Page("home", "Home");
        var edited = Page("reports", "Reports");
        var removed = Page("old", "Old");
        db.MapPages.AttachRange(kept, edited, removed);
        db.Entry(edited).Property(p => p.Title).CurrentValue = "Reports v2";
        db.MapPages.Remove(removed);
        db.MapPages.Add(Page("billing", "Billing"));
        var sameRemoved = Page("same", "Same");
        db.MapPages.Attach(sameRemoved);
        db.MapPages.Remove(sameRemoved);
        db.MapPages.Add(Page("same", "Same"));
        var swapped = Page("swap", "Before");
        db.MapPages.Attach(swapped);
        db.MapPages.Remove(swapped);
        db.MapPages.Add(Page("swap", "After"));
        db.Features.Add(new Feature
        {
            Id = Guid.CreateVersion7(), TenantId = Tenant, MapId = mapId, Name = "Exports", Description = "d", PageKeys = ["reports"],
        });

        var entry = Assert.Single(Collect(db));
        Assert.Equal("product_map.updated", entry.Action);
        Assert.Equal(mapId, entry.EntityId);
        var pages = entry.After!.RootElement.GetProperty("pages");
        Assert.Equal(["billing"], pages.GetProperty("added").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["old"], pages.GetProperty("removed").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["reports", "swap"], pages.GetProperty("changed").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["Exports"], entry.After.RootElement.GetProperty("features").GetProperty("added").EnumerateArray()
            .Select(e => e.GetString()));
    }

    [Fact]
    public void A_new_map_carries_its_pages_in_the_created_entry_and_long_lists_are_counted()
    {
        using var db = OfflineDb();
        var map = new ProductMap { Id = Guid.CreateVersion7(), TenantId = Tenant, AppId = Guid.CreateVersion7(), Version = 1, Status = "draft", Source = "manual" };
        db.ProductMaps.Add(map);
        for (var i = 0; i < 60; i++)
        {
            db.MapPages.Add(new MapPage
            {
                Id = Guid.CreateVersion7(), TenantId = Tenant, MapId = map.Id, PageKey = $"p{i:D2}", UrlPattern = "/", Title = "t", Purpose = "p",
            });
        }

        var entry = Assert.Single(Collect(db));
        Assert.Equal("product_map.created", entry.Action);
        var pages = entry.After!.RootElement.GetProperty("pages");
        Assert.Equal(AuditRedactor.MaxItems, pages.GetProperty("added").GetArrayLength());
        Assert.Equal(60, pages.GetProperty("added_count").GetInt32());
    }

    [Fact]
    public void A_child_modified_without_real_change_adds_nothing()
    {
        using var db = OfflineDb();
        var page = new MapPage { Id = Guid.CreateVersion7(), TenantId = Tenant, MapId = Guid.CreateVersion7(), PageKey = "a", UrlPattern = "/", Title = "t", Purpose = "p" };
        db.MapPages.Attach(page);
        db.Entry(page).Property(p => p.Title).IsModified = true;
        Assert.Empty(Collect(db));
    }

    [Fact]
    public void Tenant_settings_use_the_tenant_id_and_personal_data_is_masked()
    {
        using var db = OfflineDb();
        var tenant = new Tenant { Id = Tenant, Name = "Acme", Slug = "acme", WidgetKey = "pk_live_" + Secret };
        db.Tenants.Attach(tenant);
        db.Entry(tenant).Property(t => t.DataRetentionDays).CurrentValue = 30;
        db.Entry(tenant).Property(t => t.WidgetKey).CurrentValue = "pk_live_NEW" + Secret;
        db.Users.Add(new User { Id = Guid.CreateVersion7(), TenantId = Tenant, Email = "jane@acme.com", DisplayName = "Jane", Role = "editor" });
        db.LinkTokens.Add(new LinkToken
        {
            Id = Guid.CreateVersion7(), TenantId = Tenant, AppId = Guid.CreateVersion7(), TokenHash = Secret,
            Prefill = JsonDocument.Parse("""{"email":"buyer@client.com","phone":"+91 98765 43210"}"""), ExpiresAt = At.AddDays(14),
        });
        var entries = Collect(db);
        Assert.Equal(["link.created", "tenant.updated", "user.created"], entries.Select(e => e.Action).Order());
        var settings = entries.Single(e => e.EntityType == "tenant");
        Assert.Equal(Tenant, settings.TenantId);
        Assert.Equal(30, settings.After!.RootElement.GetProperty("data_retention_days").GetInt32());
        var all = string.Concat(entries.Select(Json));
        Assert.DoesNotContain(Secret, all, StringComparison.Ordinal);
        Assert.DoesNotContain("jane@acme.com", all, StringComparison.Ordinal);
        Assert.DoesNotContain("buyer@client.com", all, StringComparison.Ordinal);
        Assert.DoesNotContain("98765", all, StringComparison.Ordinal);
    }

    /// <summary>Every audited type, every field set to a value that carries the marker: no secret-named field leaks it.</summary>
    [Fact]
    public void A_secret_field_is_never_in_the_diff_for_any_audited_type()
    {
        using var db = OfflineDb();
        foreach (var type in AuditedEntities.Types)
        {
            var entity = db.Model.FindEntityType(type)!;
            var secretProps = entity.GetProperties().Where(p => AuditRedactor.IsSecretName(p.Name) && p.ClrType == typeof(string)).ToList();
            foreach (var p in secretProps)
            {
                var before = AuditRedactor.Value(p.Name, Secret)!.ToJsonString();
                Assert.DoesNotContain(Secret, before, StringComparison.Ordinal);
            }
        }

        var integration = new Integration
        {
            Id = Guid.CreateVersion7(), TenantId = Tenant, Type = "hubspot", SecretRef = Secret,
            Config = JsonDocument.Parse("{\"portal\":\"1\",\"access_token\":\"" + Secret + "\",\"auth\":{\"password\":\"" + Secret + "\"}}"),
        };
        db.Integrations.Add(integration);
        db.Personas.Add(Persona(Guid.CreateVersion7(), "Ava"));
        db.TargetApps.Add(App());
        var all = string.Concat(Collect(db).Select(Json));
        Assert.DoesNotContain(Secret, all, StringComparison.Ordinal);
        Assert.Contains("\"portal\":\"1\"", all, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("a", null, false)]
    [InlineData(null, "a", false)]
    [InlineData("a", "a", true)]
    public void Raw_equality_handles_nulls_and_strings(string? a, string? b, bool equal) =>
        Assert.Equal(equal, ConfigChangeCollector.RawEquals(a, b));

    private static readonly string[] X = ["x"];
    private static readonly string[] X2 = ["x"];
    private static readonly string[] Y = ["y"];

    [Fact]
    public void Raw_equality_compares_json_and_arrays_by_content()
    {
        Assert.True(ConfigChangeCollector.RawEquals(JsonDocument.Parse("{\"a\":1}"), JsonDocument.Parse("{\"a\":1}")));
        Assert.False(ConfigChangeCollector.RawEquals(JsonDocument.Parse("{\"a\":1}"), JsonDocument.Parse("{\"a\":2}")));
        Assert.True(ConfigChangeCollector.RawEquals(JsonDocument.Parse("{\"a\": 1, \"b\": [2]}"), JsonDocument.Parse("{\"b\":[2],\"a\":1}")));
        Assert.True(ConfigChangeCollector.RawEquals(X, X2));
        Assert.False(ConfigChangeCollector.RawEquals(X, Y));
        Assert.True(ConfigChangeCollector.RawEquals(3, 3));
    }

    private sealed class Accessor(HttpContext? context) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = context;
    }

    private static DefaultHttpContext Request(string? role)
    {
        var claims = role is null ? [] : new[] { new Claim("sub", "user-1"), new Claim(ClaimTypes.Role, role) };
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, role is null ? null : "test")),
            RequestServices = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(
                new Microsoft.Extensions.DependencyInjection.ServiceCollection()),
        };
        http.Items[ConfigAuditInterceptor.ActorItem] = (Guid?)Actor;
        return http;
    }

    private static List<AuditLogEntry> PendingAudit(DemoAgentDb db) =>
        [.. db.ChangeTracker.Entries<AuditLogEntry>().Where(e => e.State == EntityState.Added).Select(e => e.Entity)];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interceptor_adds_entries_to_the_admin_users_save(bool async)
    {
        var interceptor = new ConfigAuditInterceptor(new Accessor(Request("admin")), TimeProvider.System);
        await using var db = OfflineDb(interceptor);
        db.Personas.Add(Persona(Guid.CreateVersion7(), "Ava"));
        if (async)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
        }
        else
        {
            Assert.ThrowsAny<Exception>(() => db.SaveChanges());
        }

        var entry = Assert.Single(PendingAudit(db));
        Assert.Equal("persona.created", entry.Action);
        Assert.Equal(Actor, entry.ActorUserId);
        Assert.Null(entry.IpHash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("worker")]
    public async Task Interceptor_ignores_saves_outside_an_admin_request(string? role)
    {
        var interceptor = new ConfigAuditInterceptor(new Accessor(Request(role)), TimeProvider.System);
        await using var db = OfflineDb(interceptor);
        db.Personas.Add(Persona(Guid.CreateVersion7(), "Ava"));
        await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
        Assert.Empty(PendingAudit(db));

        var noRequest = new ConfigAuditInterceptor(new Accessor(null), TimeProvider.System);
        await using var seed = OfflineDb(noRequest);
        seed.Personas.Add(Persona(Guid.CreateVersion7(), "Bo"));
        Assert.ThrowsAny<Exception>(() => seed.SaveChanges());
        Assert.Empty(PendingAudit(seed));
    }

    [Fact]
    public async Task Interceptor_skips_saves_without_config_changes()
    {
        var interceptor = new ConfigAuditInterceptor(new Accessor(Request("owner")), TimeProvider.System);
        await using var db = OfflineDb(interceptor);
        db.Visitors.Add(new Visitor { Id = Guid.CreateVersion7(), TenantId = Tenant });
        await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
        Assert.Empty(PendingAudit(db));
    }
}
