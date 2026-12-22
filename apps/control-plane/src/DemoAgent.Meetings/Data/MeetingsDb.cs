using DemoAgent.Meetings.Domain;
using Microsoft.EntityFrameworkCore;

namespace DemoAgent.Meetings.Data;

/// <summary>
/// The meetings schema (02-database.md section 3; DDL in Core.Api's 0004_meetings_up.sql, ADR 0024). Runs as the app
/// role under RLS with the shared tenant interceptor. Core tables are touched only through parameterised SQL in
/// <see cref="CoreRecords"/>.
/// </summary>
public sealed class MeetingsDb(DbContextOptions<MeetingsDb> options) : DbContext(options)
{
    public DbSet<MeetingBot> MeetingBots => Set<MeetingBot>();

    public DbSet<CalendarConnection> CalendarConnections => Set<CalendarConnection>();

    public DbSet<CalendarEvent> CalendarEvents => Set<CalendarEvent>();

    public DbSet<EntrySettings> EntrySettings => Set<EntrySettings>();

    public DbSet<BotStatusSubscription> BotStatusSubscriptions => Set<BotStatusSubscription>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<MeetingBot>(e =>
        {
            e.ToTable("meeting_bots", "meetings");
            e.HasKey(b => b.Id);
            e.Property(b => b.Status).HasConversion(s => MeetingBotStates.ToWire(s), s => MeetingBotStates.FromWire(s));
            e.Property(b => b.BuyerContext).HasColumnType("jsonb");
        });
        modelBuilder.Entity<CalendarConnection>(e =>
        {
            e.ToTable("calendar_connections", "meetings");
            e.HasKey(c => c.Id);
        });
        modelBuilder.Entity<CalendarEvent>(e =>
        {
            e.ToTable("calendar_events", "meetings");
            e.HasKey(c => c.Id);
        });
        modelBuilder.Entity<EntrySettings>(e =>
        {
            e.ToTable("entry_settings", "meetings");
            e.HasKey(s => s.TenantId);
            e.Property(s => s.AgentAddress).HasColumnType("citext");
        });
        modelBuilder.Entity<BotStatusSubscription>(e =>
        {
            e.ToTable("bot_status_subscriptions", "meetings");
            e.HasKey(s => s.Id);
        });
    }
}
