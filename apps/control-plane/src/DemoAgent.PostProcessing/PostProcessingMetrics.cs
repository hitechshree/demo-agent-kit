using System.Diagnostics.Metrics;

namespace DemoAgent.PostProcessing;

/// <summary>
/// Metrics on meter <c>DemoAgent.PostProcessing</c>: <c>brief_delay_ms</c> (session end to brief delivered; the
/// BriefDelay alert and the p95 &lt;= 2 min target), <c>briefs_total</c> (source <c>model</c> or <c>fallback</c>,
/// attempts) and <c>brief_deliveries_total</c> (channel, outcome).
/// </summary>
public sealed class PostProcessingMetrics : IDisposable
{
    public const string MeterName = "DemoAgent.PostProcessing";

    private readonly Meter _meter;
    private readonly Histogram<double> _delay;
    private readonly Counter<long> _briefs;
    private readonly Counter<long> _deliveries;

    public PostProcessingMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        _meter = meters.Create(MeterName);
        _delay = _meter.CreateHistogram<double>("brief_delay_ms", "ms", "Session end to brief stored and delivered");
        _briefs = _meter.CreateCounter<long>("briefs_total", description: "Briefs stored");
        _deliveries = _meter.CreateCounter<long>("brief_deliveries_total", description: "Brief deliveries by channel and outcome");
    }

    public void BriefStored(string source, int attempts, TimeSpan delay)
    {
        _briefs.Add(1, new KeyValuePair<string, object?>("source", source), new KeyValuePair<string, object?>("attempts", attempts));
        _delay.Record(Math.Max(0, delay.TotalMilliseconds), new KeyValuePair<string, object?>("source", source));
    }

    public void Delivered(string channel, bool ok) =>
        _deliveries.Add(1, new KeyValuePair<string, object?>("channel", channel),
            new KeyValuePair<string, object?>("outcome", ok ? "sent" : "failed"));

    public void Dispose() => _meter.Dispose();
}
