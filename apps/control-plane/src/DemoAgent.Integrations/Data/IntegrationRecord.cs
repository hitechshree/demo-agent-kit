using System.Text.Json.Nodes;

namespace DemoAgent.Integrations.Data;

/// <summary>A row of core.integrations. <see cref="Config"/> holds non-secret settings only; secrets are behind <see cref="SecretRef"/>.</summary>
public sealed record IntegrationRecord(Guid Id, Guid TenantId, string Type, JsonObject Config, string? SecretRef, string Status);
