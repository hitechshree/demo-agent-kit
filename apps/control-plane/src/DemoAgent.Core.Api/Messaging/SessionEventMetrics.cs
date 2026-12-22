using System.Diagnostics.Metrics;
using System.Text.Json;
using DemoAgent.Shared.Contracts;
using DemoAgent.Shared.Messaging;
using DemoAgent.Shared.Telemetry;

namespace DemoAgent.Core.Api.Messaging;

/// <summary>
/// Session metrics derived from stored session events (07-infra-config.md section 4, ADR 0022). A worker lives for
/// one session, so counters it exported itself would appear once per process and never show an increase in
/// Prometheus; Core.Api is long-lived and sees every event, so it records them. Names are the series names in
/// <c>infra/prometheus/metrics.yaml</c>. Payloads come from workers: every label value is bounded to a small
/// charset and length so a bad payload cannot explode cardinality, and numbers are clamped.
/// </summary>
public sealed class SessionEventMetrics : IDisposable
{
    public const string MeterName = "DemoAgent.Core.Api";
    public const decimal MaxCostUsd = 10_000m;
    private const int MaxLabelLength = 64;
    private const int MaxModels = 16;
    private const double MaxLatencyMs = 3_600_000;
    private const double MaxDurationSeconds = 24 * 60 * 60;
    private const double MaxTokens = 1e12;

    private static readonly string[] Components = ["llm", "stt", "tts", "meeting"];
    private static readonly HashSet<string> AddressedRules =
        new(StringComparer.Ordinal) { "wake", "handover", "follow_up", "chat", "none" };
    private static readonly double[] ConfidenceBuckets = [0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9, 0.95, 1.0];
    private static readonly (string Key, string Stage)[] Stages =
        [("eos_to_stt_ms", "stt"), ("stt_to_llm_first_token_ms", "llm"), ("llm_to_tts_first_audio_ms", "tts")];

    private readonly Meter _meter;
    private readonly Histogram<double> _turnLatency;
    private readonly Histogram<double> _turnStage;
    private readonly Histogram<double> _sessionStart;
    private readonly Counter<long> _toolCalls;
    private readonly Histogram<double> _toolDuration;
    private readonly Counter<long> _toolErrors;
    private readonly Counter<long> _guardrailBlocks;
    private readonly Counter<long> _playbookRuns;
    private readonly Counter<long> _sessions;
    private readonly Counter<long> _sessionErrors;
    private readonly Counter<double> _sessionMinutes;
    private readonly Counter<double> _sessionCost;
    private readonly Counter<long> _llmTokens;
    private readonly Counter<long> _addressedChecks;
    private readonly Histogram<double> _addressedConfidence;
    private readonly Counter<long> _meetingCommands;

    public SessionEventMetrics(IMeterFactory meters)
    {
        ArgumentNullException.ThrowIfNull(meters);
        _meter = meters.Create(MeterName);
        _turnLatency = Ms("voice_turn_latency_ms", "End of buyer speech to first agent audio");
        _turnStage = Ms("voice_turn_stage_ms", "Turn latency breakdown by stage (stt, llm, tts)");
        _sessionStart = Ms("session_start_ms", "Assignment to session live");
        _toolDuration = Ms("tool_duration_ms", "Tool run time");
        _toolCalls = _meter.CreateCounter<long>("tool_calls_total", description: "Tool results by tool and ok");
        _toolErrors = _meter.CreateCounter<long>("tool_errors_total", description: "Failed tool results by error code");
        _guardrailBlocks = _meter.CreateCounter<long>("guardrail_blocks_total", description: "Guardrail blocks by kind");
        _playbookRuns = _meter.CreateCounter<long>("playbook_runs_total", description: "Finished playbooks by playbook and ok");
        _sessions = _meter.CreateCounter<long>("sessions_total", description: "Ended sessions by channel and end reason");
        _sessionErrors = _meter.CreateCounter<long>("session_errors_total", description: "Session error events by code and app");
        _sessionMinutes = _meter.CreateCounter<double>("session_minutes_total", "min", "Session minutes by tenant and channel");
        _sessionCost = _meter.CreateCounter<double>("session_cost_usd_total", "usd", "Session cost by tenant and component");
        _llmTokens = _meter.CreateCounter<long>("llm_tokens_total", description: "LLM tokens by model and direction");
        _addressedChecks = _meter.CreateCounter<long>("meeting_addressed_checks_total",
            description: "Meeting addressed decisions by outcome and rule (meeting.addressed_check)");
        _addressedConfidence = _meter.CreateHistogram("meeting_addressed_confidence", description: "Addressed-check confidence by rule",
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = ConfidenceBuckets });
        _meetingCommands = _meter.CreateCounter<long>("meeting_commands_total",
            description: "Meeting commands applied by command and source (meeting.command)");
    }

    private Histogram<double> Ms(string name, string description) =>
        _meter.CreateHistogram(name, "ms", description, advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = MetricBuckets.Milliseconds });

    /// <summary>Records the metrics of newly stored events of one session.</summary>
    public void Record(IEnumerable<SessionEvent> events, Guid tenantId, Guid appId, string channel)
    {
        ArgumentNullException.ThrowIfNull(events);
        var channelTag = Tag("channel", Label(channel));
        foreach (var e in events)
        {
            if (e.Payload.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            switch (ContractEnums.Wire(e.Type))
            {
                case "turn.latency":
                    TurnLatency(e, channelTag);
                    break;
                case "session.started":
                    if (e.LatencyMs is { } startMs)
                    {
                        _sessionStart.Record(Math.Clamp(startMs, 0, MaxLatencyMs), channelTag);
                    }

                    break;
                case "tool.result":
                    ToolResult(e);
                    break;
                case "guardrail.blocked":
                    _guardrailBlocks.Add(1, Tag("kind", Label(Text(e.Payload, "kind"))));
                    break;
                case "playbook.finished":
                    _playbookRuns.Add(1, Tag("playbook", Label(Text(e.Payload, "playbook_id"))),
                        Tag("ok", Bool(e.Payload, "ok") ? "true" : "false"));
                    break;
                case "error":
                    _sessionErrors.Add(1, Tag("code", Label(Text(e.Payload, "code"))), Tag("app_id", appId.ToString("D")));
                    break;
                case "session.ended":
                    SessionEnded(e.Payload, tenantId, channelTag);
                    break;
                case "meeting.addressed_check":
                    AddressedCheck(e.Payload);
                    break;
                case "meeting.command":
                    _meetingCommands.Add(1, Tag("command", Label(Text(e.Payload, "command"))), Tag("by", Label(Text(e.Payload, "by"))));
                    break;
                default:
                    break;
            }
        }
    }

    private void TurnLatency(SessionEvent e, KeyValuePair<string, object?> channelTag)
    {
        var total = Number(e.Payload, "total_ms") ?? e.LatencyMs;
        if (total is { } ms)
        {
            _turnLatency.Record(Math.Clamp(ms, 0, MaxLatencyMs), channelTag);
        }

        foreach (var (key, stage) in Stages)
        {
            if (Number(e.Payload, key) is { } part)
            {
                _turnStage.Record(Math.Clamp(part, 0, MaxLatencyMs), channelTag, Tag("stage", stage));
            }
        }
    }

    private void AddressedCheck(JsonElement payload)
    {
        // Workers before task 2.7 sent no rule: "unknown". Anything outside the worker's vocabulary: "other".
        var raw = Text(payload, "rule");
        var rule = Tag("rule", raw.Length == 0 ? "unknown" : AddressedRules.Contains(raw) ? raw : "other");
        _addressedChecks.Add(1, Tag("addressed", Bool(payload, "addressed") ? "true" : "false"), rule);
        if (Number(payload, "confidence") is { } confidence)
        {
            _addressedConfidence.Record(Math.Clamp(confidence, 0, 1), rule);
        }
    }

    private void ToolResult(SessionEvent e)
    {
        var tool = Tag("tool", Label(Text(e.Payload, "tool")));
        var ok = Tag("ok", Bool(e.Payload, "ok") ? "true" : "false");
        _toolCalls.Add(1, tool, ok);
        if (e.LatencyMs is { } ms)
        {
            _toolDuration.Record(Math.Clamp(ms, 0, MaxLatencyMs), tool, ok);
        }

        if (!Bool(e.Payload, "ok"))
        {
            _toolErrors.Add(1, Tag("code", Label(Text(e.Payload, "error_code"))));
        }
    }

    private void SessionEnded(JsonElement payload, Guid tenantId, KeyValuePair<string, object?> channelTag)
    {
        var tenant = Tag("tenant", tenantId.ToString("D"));
        _sessions.Add(1, channelTag, Tag("end_reason", Label(Text(payload, "end_reason"))));
        if (Number(payload, "duration_s") is { } seconds)
        {
            _sessionMinutes.Add(Math.Clamp(seconds, 0, MaxDurationSeconds) / 60, tenant, channelTag);
        }

        if (payload.TryGetProperty("cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Object)
        {
            foreach (var component in Components)
            {
                if (Number(cost, component) is { } usd && usd > 0)
                {
                    _sessionCost.Add(Math.Min(usd, (double)MaxCostUsd), tenant, Tag("component", component));
                }
            }
        }

        if (payload.TryGetProperty("llm_tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Object)
        {
            foreach (var model in tokens.EnumerateObject().Take(MaxModels))
            {
                if (model.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = Tag("model", Label(model.Name));
                foreach (var direction in (string[])["input", "output"])
                {
                    if (Number(model.Value, direction) is { } count && count > 0)
                    {
                        _llmTokens.Add((long)Math.Min(count, MaxTokens), name, Tag("direction", direction));
                    }
                }
            }
        }
    }

    private static KeyValuePair<string, object?> Tag(string key, string value) => new(key, value);

    private static string Text(JsonElement payload, string key) =>
        payload.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static bool Bool(JsonElement payload, string key) =>
        payload.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    private static double? Number(JsonElement payload, string key) =>
        payload.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
        && double.IsFinite(d)
            ? d
            : null;

    /// <summary>A label value as sent (case kept, alerts match <c>LOGIN_FAILED</c>): letters, digits and
    /// <c>_ . : / -</c>, at most 64 characters; else <c>other</c>.</summary>
    public static string Label(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "unknown";
        }

        if (value.Length > MaxLabelLength)
        {
            return "other";
        }

        foreach (var c in value)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or ':' or '/' or '-'))
            {
                return "other";
            }
        }

        return value;
    }

    public void Dispose() => _meter.Dispose();
}
