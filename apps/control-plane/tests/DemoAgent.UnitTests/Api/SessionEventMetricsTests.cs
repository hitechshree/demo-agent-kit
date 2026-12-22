using System.Diagnostics.Metrics;
using System.Text.Json;
using DemoAgent.Core.Api.Messaging;
using DemoAgent.Shared.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace DemoAgent.UnitTests.Api;

/// <summary>Session metrics derived from session events (ADR 0022).</summary>
public sealed class SessionEventMetricsTests : IDisposable
{
    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly Guid App = Guid.CreateVersion7();
    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly SessionEventMetrics _metrics;

    public SessionEventMetricsTests() => _metrics = new SessionEventMetrics(Factory);

    private IMeterFactory Factory => _services.GetRequiredService<IMeterFactory>();

    public void Dispose()
    {
        _metrics.Dispose();
        _services.Dispose();
    }

    private MetricCollector<T> Collect<T>(string name) where T : struct => new(Factory, SessionEventMetrics.MeterName, name);

    private static SessionEvent Event(SessionEventType type, string payload, int? latencyMs = null) =>
        new(SessionEventActor.System, Guid.CreateVersion7(), latencyMs, JsonDocument.Parse(payload).RootElement.Clone(),
            Guid.CreateVersion7(), null, DateTimeOffset.UtcNow, "t_0001", type);

    private void Record(params SessionEvent[] events) => _metrics.Record(events, Tenant, App, "widget");

    private static object? Tag(CollectedMeasurement<double> m, string key) => m.Tags[key];

    [Fact]
    public void Turn_latency_records_total_and_stages_by_channel()
    {
        using var total = Collect<double>("voice_turn_latency_ms");
        using var stages = Collect<double>("voice_turn_stage_ms");
        Record(
            Event(SessionEventType.Turn_latency,
                """{"eos_to_stt_ms": 200, "stt_to_llm_first_token_ms": 500, "llm_to_tts_first_audio_ms": 250, "total_ms": 950}"""),
            Event(SessionEventType.Turn_latency, """{"note": "no total"}""", latencyMs: 1100),
            Event(SessionEventType.Turn_latency, """{"total_ms": 1e12}"""));

        var values = total.GetMeasurementSnapshot().Select(m => m.Value).ToArray();
        Assert.Equal([950, 1100, 3_600_000], values);
        Assert.All(total.GetMeasurementSnapshot(), m => Assert.Equal("widget", Tag(m, "channel")));
        Assert.Equal(["stt:200", "llm:500", "tts:250"],
            stages.GetMeasurementSnapshot().Select(m => $"{Tag(m, "stage")}:{m.Value}"));
    }

    [Fact]
    public void Session_start_uses_the_started_event_latency()
    {
        using var start = Collect<double>("session_start_ms");
        Record(Event(SessionEventType.Session_started, """{"channel": "widget"}""", latencyMs: 2300),
            Event(SessionEventType.Session_started, "{}"));
        Assert.Equal(2300, Assert.Single(start.GetMeasurementSnapshot()).Value);
    }

    [Fact]
    public void Tool_results_count_calls_errors_and_duration()
    {
        using var calls = Collect<long>("tool_calls_total");
        using var errors = Collect<long>("tool_errors_total");
        using var duration = Collect<double>("tool_duration_ms");
        Record(
            Event(SessionEventType.Tool_result, """{"tool": "click", "ok": true}""", latencyMs: 300),
            Event(SessionEventType.Tool_result, """{"tool": "navigate", "ok": false, "error_code": "FORBIDDEN"}"""),
            Event(SessionEventType.Tool_result, """{"tool": "<script>alert(1)</script>", "ok": false}"""));

        Assert.Equal(["click:true", "navigate:false", "other:false"],
            calls.GetMeasurementSnapshot().Select(m => $"{m.Tags["tool"]}:{m.Tags["ok"]}"));
        Assert.Equal(["FORBIDDEN", "unknown"], errors.GetMeasurementSnapshot().Select(m => m.Tags["code"]));
        Assert.Equal(300, Assert.Single(duration.GetMeasurementSnapshot()).Value);
    }

    [Fact]
    public void Guardrails_playbooks_and_errors_are_counted()
    {
        using var blocks = Collect<long>("guardrail_blocks_total");
        using var playbooks = Collect<long>("playbook_runs_total");
        using var errors = Collect<long>("session_errors_total");
        Record(
            Event(SessionEventType.Guardrail_blocked, """{"rule_id": "r1", "kind": "button", "target": "click"}"""),
            Event(SessionEventType.Playbook_finished, """{"playbook_id": "pb-1", "ok": true}"""),
            Event(SessionEventType.Error, """{"code": "LOGIN_FAILED", "stage": "assigned"}"""));

        Assert.Equal("button", Assert.Single(blocks.GetMeasurementSnapshot()).Tags["kind"]);
        var run = Assert.Single(playbooks.GetMeasurementSnapshot());
        Assert.Equal(("pb-1", "true"), (run.Tags["playbook"], run.Tags["ok"]));
        var error = Assert.Single(errors.GetMeasurementSnapshot());
        Assert.Equal(("LOGIN_FAILED", App.ToString("D")), (error.Tags["code"], error.Tags["app_id"]));
    }

    [Fact]
    public void Session_end_records_count_minutes_cost_and_tokens()
    {
        using var sessions = Collect<long>("sessions_total");
        using var minutes = Collect<double>("session_minutes_total");
        using var cost = Collect<double>("session_cost_usd_total");
        using var tokens = Collect<long>("llm_tokens_total");
        Record(Event(SessionEventType.Session_ended, """
            {"end_reason": "buyer_left", "duration_s": 600,
             "cost_usd": {"llm": 0.25, "stt": 0.05, "tts": 0, "meeting": "x", "gpu": 9},
             "llm_tokens": {"openai/gpt-x": {"input": 1000, "output": 200}, "bad": 5, "ollama/m": {"input": 0}}}
            """));

        var ended = Assert.Single(sessions.GetMeasurementSnapshot());
        Assert.Equal(("widget", "buyer_left"), (ended.Tags["channel"], ended.Tags["end_reason"]));
        var mins = Assert.Single(minutes.GetMeasurementSnapshot());
        Assert.Equal((10.0, Tenant.ToString("D")), (mins.Value, mins.Tags["tenant"]));
        Assert.Equal(["llm:0.25", "stt:0.05"], cost.GetMeasurementSnapshot().Select(m => $"{m.Tags["component"]}:{m.Value}"));
        Assert.Equal(["openai/gpt-x:input:1000", "openai/gpt-x:output:200"],
            tokens.GetMeasurementSnapshot().Select(m => $"{m.Tags["model"]}:{m.Tags["direction"]}:{m.Value}"));
    }

    [Fact]
    public void Meeting_addressed_checks_and_commands_are_counted_with_bounded_labels()
    {
        using var checks = Collect<long>("meeting_addressed_checks_total");
        using var confidence = Collect<double>("meeting_addressed_confidence");
        using var commands = Collect<long>("meeting_commands_total");
        Record(
            Event(SessionEventType.Meeting_addressed_check, """{"addressed": true, "confidence": 1.0, "speaker": "Tom", "rule": "wake"}"""),
            Event(SessionEventType.Meeting_addressed_check, """{"addressed": false, "confidence": 0.42, "rule": "none"}"""),
            Event(SessionEventType.Meeting_addressed_check, """{"addressed": true, "confidence": 7, "rule": "<b>"}"""),
            Event(SessionEventType.Meeting_addressed_check, """{"addressed": false}"""),
            Event(SessionEventType.Meeting_command, """{"command": "pause", "by": "voice"}"""),
            Event(SessionEventType.Meeting_command, """{"command": "stop recording!", "by": "api"}"""));

        Assert.Equal(["true:wake", "false:none", "true:other", "false:unknown"],
            checks.GetMeasurementSnapshot().Select(m => $"{m.Tags["addressed"]}:{m.Tags["rule"]}"));
        Assert.Equal(["wake:1", "none:0.42", "other:1"], confidence.GetMeasurementSnapshot().Select(m => $"{m.Tags["rule"]}:{m.Value}"));
        Assert.Equal(["pause:voice", "other:api"], commands.GetMeasurementSnapshot().Select(m => $"{m.Tags["command"]}:{m.Tags["by"]}"));
    }

    [Fact]
    public void Non_object_payloads_and_other_events_are_ignored()
    {
        using var sessions = Collect<long>("sessions_total");
        Record(Event(SessionEventType.Session_ended, "[1]"), Event(SessionEventType.Open_question, """{"text": "q"}"""),
            Event(SessionEventType.Session_ended, """{"end_reason": "idle", "cost_usd": 3, "llm_tokens": []}"""));
        Assert.Equal("idle", Assert.Single(sessions.GetMeasurementSnapshot()).Tags["end_reason"]);
    }

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData("", "unknown")]
    [InlineData("Ollama/qwen3:4b", "Ollama/qwen3:4b")]
    [InlineData("has space", "other")]
    [InlineData("j***@acme.com", "other")]
    public void Labels_are_bounded(string? value, string expected) => Assert.Equal(expected, SessionEventMetrics.Label(value));

    [Fact]
    public void Long_labels_collapse_to_other() => Assert.Equal("other", SessionEventMetrics.Label(new string('a', 65)));
}
