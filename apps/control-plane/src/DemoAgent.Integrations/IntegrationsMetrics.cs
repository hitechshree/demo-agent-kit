using System.Diagnostics.Metrics;

namespace DemoAgent.Integrations;

/// <summary>Meter <c>DemoAgent.Integrations</c>: <c>integration_deliveries_total</c> (kind, event or CRM type, outcome).</summary>
public sealed class IntegrationsMetrics : IDisposable
{
    public const string MeterName = "DemoAgent.Integrations";
    private readonly Meter _meter;
    private readonly Counter<long> _deliveries;

    public IntegrationsMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        _meter = meters.Create(MeterName);
        _deliveries = _meter.CreateCounter<long>("integration_deliveries_total", description: "CRM syncs and webhook attempts by outcome");
    }

    public void Delivery(string kind, string target, string outcome) =>
        _deliveries.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("target", target),
            new KeyValuePair<string, object?>("outcome", outcome));

    public void Dispose() => _meter.Dispose();
}
