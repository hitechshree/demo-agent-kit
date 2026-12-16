using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DemoAgent.Core.Api.Data.Migrations;

/// <summary>
/// <c>core.usage_monthly.doc_parse_pages</c> (ADR 0037), written by DemoAgent.Ingestion's Sarvam document parser. DDL
/// in Data/Migrations/Sql/0005_doc_parse_usage_*.sql. The Core.Api model does not map the column (it has a default),
/// so the target model is unchanged.
/// </summary>
public partial class DocParseUsage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0005_doc_parse_usage_up.sql"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0005_doc_parse_usage_down.sql"));
    }
}
