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
    }
}
