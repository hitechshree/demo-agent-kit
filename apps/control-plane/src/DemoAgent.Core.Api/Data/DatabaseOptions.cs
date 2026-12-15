using Microsoft.Extensions.Configuration;

namespace DemoAgent.Core.Api.Data;

/// <summary>Connection strings per database role (docs/build/07-infra-config.md). Values come from the environment.</summary>
public sealed class DatabaseOptions
{
    /// <summary>demoagent_app: every request and consumer. Subject to row-level security.</summary>
    [ConfigurationKeyName("POSTGRES_CONNECTION")]
    public string AppConnection { get; set; } = string.Empty;

    /// <summary>demoagent_migrator: owns the schema; used only by <c>migrate</c>.</summary>
    [ConfigurationKeyName("POSTGRES_MIGRATOR_CONNECTION")]
    public string MigratorConnection { get; set; } = string.Empty;

    /// <summary>demoagent_ops (BYPASSRLS): partition maintenance only in Core.Api. Every query is code-reviewed.</summary>
    [ConfigurationKeyName("POSTGRES_OPS_CONNECTION")]
    public string OpsConnection { get; set; } = string.Empty;
}
