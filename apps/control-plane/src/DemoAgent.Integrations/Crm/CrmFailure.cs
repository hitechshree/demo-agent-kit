namespace DemoAgent.Integrations.Crm;

/// <summary>How a CRM call failed: retried (transient), retried after a token refresh (auth), or given up (permanent).</summary>
public enum CrmFailure
{
    Transient,
    Auth,
    Permanent,
}
