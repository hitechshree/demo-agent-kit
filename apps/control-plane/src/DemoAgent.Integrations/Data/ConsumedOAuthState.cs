namespace DemoAgent.Integrations.Data;

/// <summary>A pending install found by its state hash and deleted (single use).</summary>
public sealed record ConsumedOAuthState(Guid TenantId, string CodeVerifier, Guid? CreatedBy);
