using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DemoAgent.Core.Api.Data.Migrations;

/// <summary>
/// Meeting entry points (task 2.5, ADR 0034), used by DemoAgent.Meetings. DDL in
/// Data/Migrations/Sql/0008_meeting_entry_points_*.sql. The Core.Api model does not map these tables, so the target
/// model is unchanged.
/// </summary>
public partial class MeetingEntryPoints : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0008_meeting_entry_points_up.sql"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0008_meeting_entry_points_down.sql"));
    }
}
