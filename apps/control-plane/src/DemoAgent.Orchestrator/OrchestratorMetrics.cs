using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace DemoAgent.Orchestrator;

/// <summary>
/// Capacity metrics of 07-infra-config.md section 4: <c>ready_workers</c> (gauge per region, refreshed by the
/// sweeper) and <c>assign_wait_ms</c> (histogram, outcome assigned or timeout).
/// </summary>
public sealed class OrchestratorMetrics : IDisposable
{
    public const string MeterName = "DemoAgent.Orchestrator";

    private readonly Meter _meter;
    private readonly Histogram<double> _assignWait;
    private readonly ConcurrentDictionary<string, long> _ready = new(StringComparer.Ordinal);

    public OrchestratorMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        _meter = meters.Create(MeterName);
        _assignWait = _meter.CreateHistogram<double>("assign_wait_ms", "ms", "Time to hand a session to a worker");
        _meter.CreateObservableGauge("ready_workers",
            () => _ready.Select(r => new Measurement<long>(r.Value, new KeyValuePair<string, object?>("region", r.Key))),
            description: "Warm workers waiting for a session");
    }

    public void RecordAssignWait(TimeSpan elapsed, string outcome) =>
        _assignWait.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("outcome", outcome));

    public void SetReadyWorkers(string region, long count) => _ready[region] = count;

    public long ReadyWorkers(string region) => _ready.TryGetValue(region, out var count) ? count : 0;

    public void Dispose() => _meter.Dispose();
}
