namespace DemoAgent.Shared.Secrets;

/// <summary>
/// Secrets such as target-app credentials (hard rule 4). Values are read by code only: never logged, never put in
/// prompts, events or responses. Refs look like <c>tenant/{tenant_id}/app/{app_id}/login</c> (01-contracts.md).
/// </summary>
public interface ISecretStore
{
    /// <summary>The secret's JSON object, or null when the ref does not exist.</summary>
    Task<IReadOnlyDictionary<string, string>?> GetAsync(string secretRef, CancellationToken ct);

    /// <summary>Creates or replaces the secret.</summary>
    Task SetAsync(string secretRef, IReadOnlyDictionary<string, string> value, CancellationToken ct);
}
