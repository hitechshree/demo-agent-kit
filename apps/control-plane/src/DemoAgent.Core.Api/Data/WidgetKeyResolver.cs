namespace DemoAgent.Core.Api.Data;

/// <summary>The tenant behind a publishable widget key, and the origins it may be used from.</summary>
public sealed record WidgetTenant(Guid TenantId, IReadOnlyList<string> AllowedOrigins);

/// <summary>
/// Resolves a publishable widget key (03-api.md section 1) as demoagent_ops: it runs before any tenant is known, and
/// RLS on core.tenants would hide every row. Reads only id and allowed_widget_origins (ADR 0012).
/// </summary>
public sealed class WidgetKeyResolver(OpsDataSource ops)
{
    public async Task<WidgetTenant?> ResolveAsync(string widgetKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(widgetKey) || widgetKey.Length > 80)
        {
            return null;
        }

        var command = ops.CreateCommand("SELECT id, allowed_widget_origins FROM core.tenants WHERE widget_key = @key");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("key", widgetKey);
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                return await reader.ReadAsync(ct).ConfigureAwait(false)
                    ? new WidgetTenant(reader.GetGuid(0), reader.GetFieldValue<string[]>(1))
                    : null;
            }
        }
    }
}
