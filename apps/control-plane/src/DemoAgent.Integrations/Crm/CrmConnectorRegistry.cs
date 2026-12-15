namespace DemoAgent.Integrations.Crm;

/// <summary>The connector per CRM type (live adapters or fakes, chosen by CRM_CONNECTORS at startup).</summary>
public sealed class CrmConnectorRegistry(IEnumerable<ICrmConnector> connectors)
{
    private readonly Dictionary<string, ICrmConnector> _byType = connectors.ToDictionary(c => c.Type, StringComparer.Ordinal);

    public ICrmConnector? Find(string type) => _byType.GetValueOrDefault(type);
}
