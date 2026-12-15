using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DemoAgent.Core.Api.Data.Migrations;

/// <summary>Publishable widget key per tenant (ADR 0012). DDL in Data/Migrations/Sql/0002_widget_key_*.sql.</summary>
public partial class WidgetKey : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0002_widget_key_up.sql"));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(DemoAgent.Core.Api.Data.SqlScripts.Load("0002_widget_key_down.sql"));
    }
}
