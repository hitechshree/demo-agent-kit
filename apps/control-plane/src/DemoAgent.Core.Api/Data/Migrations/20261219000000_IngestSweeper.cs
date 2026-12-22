using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DemoAgent.Core.Api.Data.Migrations;

/// <summary>Ingestion sweeper columns (ADR 0047). DDL in Data/Migrations/Sql/0012_ingest_sweeper_*.sql.</summary>
public partial class IngestSweeper : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0012_ingest_sweeper_up.sql"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0012_ingest_sweeper_down.sql"));
    }
}
