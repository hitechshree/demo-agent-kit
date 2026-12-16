using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DemoAgent.Core.Api.Data.Migrations;

/// <summary>
/// Slide decks for meetings and the persona option "start meetings with slides N..M" (task 2.4, ADR 0032). DDL in
/// Data/Migrations/Sql/0005_slides_*.sql (next free number on this branch; renumber at merge if 2.3/2.5 also add 0005).
/// </summary>
public partial class Slides : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0005_slides_up.sql"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0005_slides_down.sql"));
    }
}
