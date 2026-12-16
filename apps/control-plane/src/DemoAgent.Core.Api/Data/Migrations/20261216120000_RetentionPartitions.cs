using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DemoAgent.Core.Api.Data.Migrations;

/// <summary>Dropping expired session_events partitions (ADR 0042). DDL in Data/Migrations/Sql/0006_retention_partitions_*.sql.</summary>
[DbContext(typeof(DemoAgentDb))]
[Migration("20261216120000_RetentionPartitions")]
public partial class RetentionPartitions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0006_retention_partitions_up.sql"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0006_retention_partitions_down.sql"));
    }
}
