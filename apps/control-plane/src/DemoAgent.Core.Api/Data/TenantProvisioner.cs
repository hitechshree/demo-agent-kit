using DemoAgent.Core.Api.Data.Entities;

namespace DemoAgent.Core.Api.Data;

/// <summary>
/// Creates tenant rows. The app role may not insert into <c>core.tenants</c> (ADR 0011), so this runs as
/// demoagent_ops. Idempotent on the tenant id.
/// </summary>
public sealed class TenantProvisioner(OpsDataSource ops)
{
    /// <summary>Inserts the tenant unless a tenant with its id exists. Returns true when it was created.</summary>
    public async Task<bool> EnsureAsync(Tenant tenant, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        var command = ops.CreateCommand("""
            INSERT INTO core.tenants (id, name, slug, plan, region, allowed_widget_origins, widget_key)
            VALUES (@id, @name, @slug, @plan, @region, @origins, @widget_key)
            ON CONFLICT (id) DO NOTHING
            """);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("id", tenant.Id);
            command.Parameters.AddWithValue("name", tenant.Name);
            command.Parameters.AddWithValue("slug", tenant.Slug);
            command.Parameters.AddWithValue("plan", tenant.Plan);
            command.Parameters.AddWithValue("region", tenant.Region);
            command.Parameters.AddWithValue("origins", tenant.AllowedWidgetOrigins);
            command.Parameters.AddWithValue("widget_key", (object?)tenant.WidgetKey ?? DBNull.Value);
            return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
    }
}
