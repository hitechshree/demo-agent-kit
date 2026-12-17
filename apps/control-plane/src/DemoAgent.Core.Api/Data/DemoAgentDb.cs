using DemoAgent.Core.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Core.Api.Data;

/// <summary>
/// The control-plane database (docs/build/02-database.md). The schema is created by SQL migrations
/// (Data/Migrations/Sql); this model only maps it. A schema-parity integration test keeps the two in step (ADR 0011).
/// </summary>
public sealed class DemoAgentDb(DbContextOptions<DemoAgentDb> options) : DbContext(options)
{
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<User> Users => Set<User>();
    public DbSet<TargetApp> TargetApps => Set<TargetApp>();
    public DbSet<ProductMap> ProductMaps => Set<ProductMap>();
    public DbSet<MapPage> MapPages => Set<MapPage>();
    public DbSet<Feature> Features => Set<Feature>();
    public DbSet<ForbiddenRule> ForbiddenRules => Set<ForbiddenRule>();
    public DbSet<Playbook> Playbooks => Set<Playbook>();
    public DbSet<Persona> Personas => Set<Persona>();
    public DbSet<Visitor> Visitors => Set<Visitor>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<SessionEvent> SessionEvents => Set<SessionEvent>();
    public DbSet<Brief> Briefs => Set<Brief>();
    public DbSet<LinkToken> LinkTokens => Set<LinkToken>();
    public DbSet<Integration> Integrations => Set<Integration>();
    public DbSet<OAuthState> OAuthStates => Set<OAuthState>();
    public DbSet<IntegrationDelivery> IntegrationDeliveries => Set<IntegrationDelivery>();
    public DbSet<AuditLogEntry> AuditLog => Set<AuditLogEntry>();
    public DbSet<UsageMonthly> UsageMonthly => Set<UsageMonthly>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<KnowledgeSource> KnowledgeSources => Set<KnowledgeSource>();
    public DbSet<KnowledgeChunk> KnowledgeChunks => Set<KnowledgeChunk>();
    public DbSet<Deck> Decks => Set<Deck>();
    public DbSet<DeckSlide> DeckSlides => Set<DeckSlide>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasPostgresExtension("vector").HasPostgresExtension("citext").HasPostgresExtension("pg_trgm");
        SchemaMapping.Apply(modelBuilder);
    }
}
