namespace DemoAgent.Shared.Tenancy;

/// <summary>
/// The tenant of the current request or message. Set only from a validated JWT claim or an AssignSession message
/// (hard rule 7); never from a request body or query string.
/// </summary>
public interface ITenantContext
{
    /// <summary>The current tenant, or null when none has been established (database access then fails closed).</summary>
    Guid? TenantId { get; }
}
