using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using DemoAgent.Shared.Telemetry;

namespace DemoAgent.Orchestrator;

/// <summary>
/// Capacity metrics of 07-infra-config.md section 4: <c>ready_workers</c> (gauge per region, refreshed by the
/// sweeper), <c>assign_wait_ms</c> (histogram, outcome assigned or timeout) and worker CPU/memory from heartbeats
/// (<c>worker_cpu_pct</c>, <c>worker_mem_mb</c>, ADR 0022).
/// </summary>
public sealed class OrchestratorMetrics : IDisposable
{
    public const string MeterName = "DemoAgent.Orchestrator";

    private readonly Meter _meter;
    private readonly Histogram<double> _assignWait;
    private readonly Histogram<double> _workerCpu;
    private readonly Histogram<double> _workerMem;
    private readonly ConcurrentDictionary<string, long> _ready = new(StringComparer.Ordinal);

    public OrchestratorMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        _meter = meters.Create(MeterName);
        _assignWait = _meter.CreateHistogram("assign_wait_ms", "ms", "Time to hand a session to a worker",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = MetricBuckets.Milliseconds });
        _workerCpu = _meter.CreateHistogram("worker_cpu_pct", "%", "Worker CPU from WorkerHeartbeat",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = MetricBuckets.Percent });
        _workerMem = _meter.CreateHistogram("worker_mem_mb", "MBy", "Worker resident memory from WorkerHeartbeat",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = MetricBuckets.Megabytes });
        _meter.CreateObservableGauge("ready_workers",
            () => _ready.Select(r => new Measurement<long>(r.Value, new KeyValuePair<string, object?>("region", r.Key))),
            description: "Warm workers waiting for a session");
    }

    public void RecordAssignWait(TimeSpan elapsed, string outcome) =>
        _assignWait.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>One heartbeat's CPU and memory (values clamped to sane ranges; the worker is not trusted).</summary>
    public void RecordWorkerLoad(string region, string state, double cpuPct, double memMb)
    {
        var tags = new TagList { { "region", region }, { "state", state } };
        _workerCpu.Record(double.IsFinite(cpuPct) ? Math.Clamp(cpuPct, 0, 10_000) : 0, tags);
        _workerMem.Record(double.IsFinite(memMb) ? Math.Clamp(memMb, 0, 1_000_000) : 0, tags);
    }

    public void SetReadyWorkers(string region, long count) => _ready[region] = count;

    public long ReadyWorkers(string region) => _ready.TryGetValue(region, out var count) ? count : 0;

    public void Dispose() => _meter.Dispose();
}
