using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DemoAgent.Core.Api.Data.Migrations;

/// <summary>Usage metering and plans (ADR 0027). DDL in Data/Migrations/Sql/0005_usage_*.sql.</summary>
public partial class Usage : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0005_usage_up.sql"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0005_usage_down.sql"));
    }
}
