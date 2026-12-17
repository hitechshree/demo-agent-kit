using DemoAgent.Core.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Data;

/// <summary>Table names, keys and column types that differ from the snake_case defaults.</summary>
internal static class SchemaMapping
{
    public const string Core = "core";
    public const string Knowledge = "knowledge";
    private const string Citext = "citext";
    private const string Embedding = "vector(1536)";

    public static void Apply(ModelBuilder b)
    {
        b.Entity<Tenant>().ToTable("tenants", Core);
        b.Entity<User>(e =>
        {
            e.ToTable("users", Core);
            e.Property(x => x.Email).HasColumnType(Citext);
        });
        b.Entity<TargetApp>().ToTable("target_apps", Core);
        b.Entity<ProductMap>().ToTable("product_maps", Core);
        b.Entity<MapPage>().ToTable("map_pages", Core);
        b.Entity<Feature>().ToTable("features", Core);
        b.Entity<ForbiddenRule>().ToTable("forbidden_rules", Core);
        b.Entity<Playbook>(e =>
        {
            e.ToTable("playbooks", Core);
            e.Property(x => x.IntentEmbedding).HasColumnType(Embedding);
        });
        b.Entity<Persona>().ToTable("personas", Core);
        b.Entity<Visitor>(e =>
        {
            e.ToTable("visitors", Core);
            e.Property(x => x.Email).HasColumnType(Citext);
        });
        b.Entity<Session>(e =>
        {
            e.ToTable("sessions", Core);
            e.Property(x => x.CostUsd).HasPrecision(10, 4);
        });
        b.Entity<SessionEvent>(e =>
        {
            e.ToTable("session_events", Core);
            e.HasKey(x => new { x.Id, x.Ts });
        });
        b.Entity<Brief>().ToTable("briefs", Core);
        b.Entity<LinkToken>().ToTable("link_tokens", Core);
        b.Entity<Integration>().ToTable("integrations", Core);
        b.Entity<OAuthState>().ToTable("oauth_states", Core);
        b.Entity<IntegrationDelivery>().ToTable("integration_deliveries", Core);
        b.Entity<AuditLogEntry>().ToTable("audit_log", Core);
        b.Entity<Job>().ToTable("jobs", Core);
        b.Entity<UsageMonthly>(e =>
        {
            e.ToTable("usage_monthly", Core);
            e.HasKey(x => new { x.TenantId, x.Month });
            e.Property(x => x.Minutes).HasPrecision(12, 2);
            e.Property(x => x.MeetingMinutes).HasPrecision(12, 2);
            e.Property(x => x.CostUsd).HasPrecision(12, 4);
            e.Property(x => x.Alert80SentAt).HasColumnName("alert_80_sent_at");
            e.Property(x => x.Alert100SentAt).HasColumnName("alert_100_sent_at");
        });
        b.Entity<KnowledgeSource>().ToTable("sources", Knowledge);
        b.Entity<KnowledgeChunk>(e =>
        {
            e.ToTable("chunks", Knowledge);
            e.Property(x => x.Embedding).HasColumnType(Embedding);
        });
        b.Entity<Deck>().ToTable("decks", Knowledge);
        b.Entity<DeckSlide>(e =>
        {
            e.ToTable("deck_slides", Knowledge);
            e.HasKey(x => new { x.DeckId, x.SlideIndex });
        });
    }
}
