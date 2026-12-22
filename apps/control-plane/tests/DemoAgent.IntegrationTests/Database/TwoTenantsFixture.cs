using System.Text.Json;
using DemoAgent.Core.Api.Data;
using DemoAgent.Core.Api.Data.Entities;
using DemoAgent.Core.Api.Seed;
using DemoAgent.Shared.Tenancy;
using Microsoft.Extensions.Logging.Abstractions;

namespace DemoAgent.IntegrationTests.Database;

/// <summary>
/// A migrated database with the dev seed (internal tenant A) and a second tenant B that has at least one row in every
/// tenant-scoped table, so isolation tests cannot pass on an empty table.
/// </summary>
public sealed class TwoTenantsFixture : IAsyncLifetime
{
    public PostgresFixture Db { get; } = new();

    public Guid TenantB { get; } = Guid.CreateVersion7();

    public Guid AppB { get; } = Guid.CreateVersion7();

    public Guid MapB { get; } = Guid.CreateVersion7();

    public Guid SessionB { get; } = Guid.CreateVersion7();

    public Guid IntegrationB { get; } = Guid.CreateVersion7();

    public async Task InitializeAsync()
    {
        await Db.InitializeAsync();
        var context = new TenantContext();
        await using (var seedDb = Db.CreateDb(Roles.App, DevSeeder.InternalTenantId))
        {
            await new DevSeeder(seedDb, context, new TenantProvisioner(Db.Ops),
                    new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<DevSeeder>.Instance)
                .SeedAsync(default);
        }

        await SeedTenantBAsync();
    }

    public Task DisposeAsync() => Db.DisposeAsync();

    private async Task SeedTenantBAsync()
    {
        var b = TenantB;
        await new TenantProvisioner(Db.Ops).EnsureAsync(
            new Tenant { Id = b, Name = "Other", Slug = "other-" + b.ToString("N")[..8] }, default);
        await using var context = Db.CreateDb(Roles.App, b);
        var user = Guid.CreateVersion7();
        var persona = Guid.CreateVersion7();
        var visitor = Guid.CreateVersion7();
        var link = Guid.CreateVersion7();
        var source = Guid.CreateVersion7();
        var empty = JsonDocument.Parse("{}");

        context.Users.Add(new User { Id = user, TenantId = b, Email = "x@other.test", DisplayName = "X", Role = "owner" });
        context.TargetApps.Add(new TargetApp
        {
            Id = AppB, TenantId = b, Name = "Other App", BaseUrl = "https://other.test",
            UrlAllowlist = ["https://other.test/**"], LoginMethod = "password", CredentialRef = "other/login",
        });
        context.Personas.Add(new Persona
        {
            Id = persona, TenantId = b, Name = "Max", DisplayTitle = "Max", Voice = empty,
            QualificationFields = JsonDocument.Parse("[]"),
        });
        context.Visitors.Add(new Visitor { Id = visitor, TenantId = b, Email = "v@buyer.test" });
        context.Integrations.Add(new Integration { Id = IntegrationB, TenantId = b, Type = "slack", Config = empty });
        context.OAuthStates.Add(new OAuthState
        {
            Id = Guid.CreateVersion7(), TenantId = b, Type = "hubspot", StateHash = new string('b', 64),
            CodeVerifier = new string('v', 43), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
        });
        context.AuditLog.Add(new AuditLogEntry
        {
            Id = Guid.CreateVersion7(), TenantId = b, Action = "create", EntityType = "target_app", EntityId = AppB,
        });
        context.UsageMonthly.Add(new UsageMonthly { TenantId = b, Month = new DateOnly(2026, 12, 1) });
        await context.SaveChangesAsync();

        context.ProductMaps.Add(new ProductMap
        {
            Id = MapB, TenantId = b, AppId = AppB, Version = 1, Status = "draft", Source = "manual", CreatedBy = user,
        });
        context.ForbiddenRules.Add(new ForbiddenRule
        {
            Id = Guid.CreateVersion7(), TenantId = b, AppId = AppB, Kind = "url", Pattern = empty, Reason = "r",
        });
        context.Playbooks.Add(new Playbook
        {
            Id = Guid.CreateVersion7(), TenantId = b, AppId = AppB, Intent = "x", TriggerPhrases = ["a", "b", "c"],
            Steps = JsonDocument.Parse("[]"), SuccessCheck = empty,
        });
        context.LinkTokens.Add(new LinkToken
        {
            Id = link, TenantId = b, AppId = AppB, TokenHash = "hash-" + b.ToString("N"),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
        });
        context.KnowledgeSources.Add(new KnowledgeSource
        {
            Id = source, TenantId = b, AppId = AppB, Type = "url", Uri = "https://other.test/docs",
        });
        await context.SaveChangesAsync();

        context.MapPages.Add(new MapPage
        {
            Id = Guid.CreateVersion7(), TenantId = b, MapId = MapB, PageKey = "home", UrlPattern = "/", Title = "Home",
            Purpose = "p",
        });
        context.Jobs.Add(new Job { Id = Guid.CreateVersion7(), TenantId = b, AppId = AppB, Kind = JobStatuses.KindExplore });
        context.Features.Add(new Feature { Id = Guid.CreateVersion7(), TenantId = b, MapId = MapB, Name = "F", Description = "d" });
        var deck = Guid.CreateVersion7();
        context.Decks.Add(new Deck
        {
            Id = deck, TenantId = b, AppId = AppB, Title = "Deck", SourceKey = "tenant/b/decks/source.pdf", SourceType = "pdf",
            Status = "ready", SlideCount = 1,
        });
        context.KnowledgeChunks.Add(new KnowledgeChunk
        {
            Id = Guid.CreateVersion7(), TenantId = b, SourceId = source, DocUri = "https://other.test/docs",
            Text = "text", TokenCount = 1, Embedding = new Pgvector.Vector(new float[1536]), ContentHash = "h",
        });
        context.Sessions.Add(new Session
        {
            Id = SessionB, TenantId = b, AppId = AppB, PersonaId = persona, MapVersionId = MapB, VisitorId = visitor,
            LinkTokenId = link, Channel = "link", Status = "completed", Region = "in",
        });
        await context.SaveChangesAsync();

        context.DeckSlides.Add(new DeckSlide { TenantId = b, DeckId = deck, SlideIndex = 0, ImageKey = "tenant/b/decks/0.png" });
        context.SessionEvents.Add(new SessionEvent
        {
            Id = Guid.CreateVersion7(), TenantId = b, SessionId = SessionB, Ts = DateTimeOffset.UtcNow,
            Type = "session.started", Actor = "system", Payload = empty,
        });
        context.Briefs.Add(new Brief
        {
            Id = Guid.CreateVersion7(), TenantId = b, SessionId = SessionB, Body = empty, LeadScore = "warm",
            Model = "fake", PromptVersion = "v1",
        });
        context.IntegrationDeliveries.Add(new IntegrationDelivery
        {
            Id = Guid.CreateVersion7(), TenantId = b, IntegrationId = IntegrationB, Kind = "crm", EventType = "brief.ready",
            EventId = Guid.CreateVersion7(), SessionId = SessionB, Status = "failed", Attempts = 3,
        });
        await context.SaveChangesAsync();
    }
}
