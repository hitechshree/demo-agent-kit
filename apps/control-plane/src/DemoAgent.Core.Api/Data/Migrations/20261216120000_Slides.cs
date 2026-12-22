using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DemoAgent.Core.Api.Data.Migrations;

/// <summary>
/// Slide decks for meetings and the persona option "start meetings with slides N..M" (task 2.4, ADR 0032). DDL in
/// Data/Migrations/Sql/0006_slides_*.sql (renumbered from 0005 at merge; 0005 is explore_jobs).
/// </summary>
public partial class Slides : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0006_slides_up.sql"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0006_slides_down.sql"));
    }
}
