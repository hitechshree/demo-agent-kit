namespace DemoAgent.Shared.Tenancy;

/// <summary>Scoped holder for the current tenant. The tenant can be set once per scope and never changed.</summary>
public sealed class TenantContext : ITenantContext
{
    private Guid? _tenantId;

    /// <inheritdoc />
    public Guid? TenantId => _tenantId;

    /// <summary>Sets the tenant for this scope. Setting a different tenant afterwards throws.</summary>
    public void Set(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("Tenant id must not be empty.", nameof(tenantId));
        }

        if (_tenantId is { } current && current != tenantId)
        {
            throw new InvalidOperationException("The tenant of this scope is already set to a different tenant.");
        }

        _tenantId = tenantId;
    }
}
