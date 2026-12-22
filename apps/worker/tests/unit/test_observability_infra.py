"""Grafana dashboards, Prometheus rules and the metrics catalogue (infra/, task 1.13, ADR 0022).

Structural checks of every dashboard and rule file, PromQL parsed with a real parser (promql-parser), every
metric a query uses listed in infra/prometheus/metrics.yaml with the labels it uses, and every catalogue
entry marked `emitted` actually created by the code of its emitter.
"""

from __future__ import annotations

import json
import re
from functools import cache
from pathlib import Path
from typing import Any

import promql_parser
import pytest
import yaml

REPO = Path(__file__).resolve().parents[4]
INFRA = REPO / "infra"
DASHBOARDS = sorted((INFRA / "grafana" / "dashboards").glob("*.json"))
ALERTS = INFRA / "prometheus" / "alerts.yml"
CATALOGUE = INFRA / "prometheus" / "metrics.yaml"
HISTOGRAM_SUFFIXES = ("_bucket", "_sum", "_count")
GRAFANA_VARS = {"$__rate_interval": "1m", "$__range": "1h", "$__interval": "1m"}
REQUIRED_ALERTS = {
    "VoiceLatencyHigh": "page",
    "NoWarmWorkers": "page",
    "ToolErrorSpike": "warn",
    "LoginFailures": "warn",
    "ProviderCircuitOpen": "warn",
    "BriefDelay": "warn",
    "MeetingJoinFailures": "warn",
}
MEETING_ALERTS = {"MeetingBotsFailing", "MeetingVoiceLatencyHigh", "MeetingWaitingRoomTimeouts"}
EMITTER_SOURCES = {
    "core-api": REPO / "apps/control-plane/src/DemoAgent.Core.Api",
    "orchestrator": REPO / "apps/control-plane/src/DemoAgent.Orchestrator",
    "meetings": REPO / "apps/control-plane/src/DemoAgent.Meetings",
    "worker": REPO / "apps/worker/demo_agent",
}


@cache
def catalogue() -> dict[str, dict[str, Any]]:
    data = yaml.safe_load(CATALOGUE.read_text(encoding="utf-8"))
    metrics: dict[str, dict[str, Any]] = data["metrics"]
    return metrics


@cache
def common_labels() -> frozenset[str]:
    return frozenset(yaml.safe_load(CATALOGUE.read_text(encoding="utf-8"))["common_labels"])


def base_name(series: str) -> str:
    """`x_ms_bucket` -> `x_ms` when `x_ms` is a catalogued histogram."""
    for suffix in HISTOGRAM_SUFFIXES:
        stem = series.removesuffix(suffix)
        if stem != series and catalogue().get(stem, {}).get("type") == "histogram":
            return stem
    return series


def walk(node: Any, found: list[tuple[str, set[str]]]) -> None:
    """Collect (series name, label names used in matchers, grouping) from a parsed PromQL expression."""
    kind = type(node).__name__
    if kind == "VectorSelector":
        names = {m.name for m in node.matchers.matchers}
        found.append((node.name, names))
        return
    if kind == "AggregateExpr" and node.modifier is not None:
        found.append(("", set(node.modifier.labels)))
    for attr in ("expr", "lhs", "rhs", "param", "vector_selector"):
        child = getattr(node, attr, None)
        if child is not None and not isinstance(child, str | int | float):
            walk(child, found)
    for arg in getattr(node, "args", None) or []:
        walk(arg, found)


def check_expr(expr: str, where: str) -> set[str]:
    for var, value in GRAFANA_VARS.items():
        expr = expr.replace(var, value)
    try:
        parsed = promql_parser.parse(expr)
    except Exception as exc:
        pytest.fail(f"{where}: invalid PromQL ({exc}): {expr}")
    found: list[tuple[str, set[str]]] = []
    walk(parsed, found)
    used: set[str] = set()
    labels_used: set[str] = set()
    for series, labels in found:
        labels_used |= labels
        if not series:
            continue
        name = base_name(series)
        assert name in catalogue(), f"{where}: metric {series} is not in {CATALOGUE.name}"
        used.add(name)
    allowed = set(common_labels()) | {"le"}
    for name in used:
        allowed |= set(catalogue()[name]["labels"])
    unknown = labels_used - allowed
    assert not unknown, f"{where}: labels {sorted(unknown)} are not catalogued for {sorted(used)}"
    assert used, f"{where}: query uses no metric"
    return used


# ----- catalogue -----


def test_catalogue_entries_are_well_formed() -> None:
    assert catalogue()
    for name, entry in catalogue().items():
        assert re.fullmatch(r"[a-z][a-z0-9_]*", name), name
        assert entry["type"] in {"counter", "histogram", "gauge"}, name
        assert entry["status"] in {"emitted", "to_wire"}, name
        assert isinstance(entry["labels"], list) and entry["help"], name
        assert name.endswith("_total") == (entry["type"] == "counter"), f"{name}: counters end in _total"


def test_emitted_metrics_are_created_by_their_emitter() -> None:
    sources: dict[str, str] = {}
    for emitter, root in EMITTER_SOURCES.items():
        suffix = "*.py" if emitter == "worker" else "*.cs"
        sources[emitter] = "\n".join(p.read_text(encoding="utf-8") for p in root.rglob(suffix))
    for name, entry in catalogue().items():
        text = sources.get(entry["emitter"])
        if text is None:
            assert entry["status"] == "to_wire", f"{name}: emitter {entry['emitter']} has no source check"
            continue
        if entry["status"] == "emitted" or entry["emitter"] == "worker":
            assert f'"{name}"' in text, f"{name}: no instrument named so in {entry['emitter']}"


# ----- dashboards -----


def panels(dashboard: dict[str, Any]) -> list[dict[str, Any]]:
    out: list[dict[str, Any]] = []
    for p in dashboard["panels"]:
        out.append(p)
        out.extend(p.get("panels", []))
    return out


def test_the_four_dashboards_exist_with_unique_uids() -> None:
    uids = [json.loads(p.read_text(encoding="utf-8"))["uid"] for p in DASHBOARDS]
    assert len(DASHBOARDS) >= 4 and len(set(uids)) == len(uids)
    assert {
        "demoagent-voice-latency",
        "demoagent-agent-reliability",
        "demoagent-capacity",
        "demoagent-cost",
    } <= set(uids)


@pytest.mark.parametrize("path", DASHBOARDS, ids=lambda p: p.name)
def test_dashboard_structure_and_queries(path: Path) -> None:
    d = json.loads(path.read_text(encoding="utf-8"))
    for key in ("uid", "title", "panels", "schemaVersion", "time"):
        assert key in d, f"{path.name}: missing {key}"
    ids = [p["id"] for p in panels(d)]
    assert len(set(ids)) == len(ids), f"{path.name}: duplicate panel ids"
    for p in panels(d):
        where = f"{path.name} panel {p['id']} ({p['title']})"
        grid = p["gridPos"]
        assert grid["x"] + grid["w"] <= 24 and grid["w"] > 0 and grid["h"] > 0, where
        assert p["datasource"]["uid"] == "prometheus", where
        assert p["targets"], where
        refs = [t["refId"] for t in p["targets"]]
        assert len(set(refs)) == len(refs), where
        for t in p["targets"]:
            check_expr(t["expr"], where)


def test_dashboards_cover_the_spec_sections() -> None:
    used: set[str] = set()
    for path in DASHBOARDS:
        for p in panels(json.loads(path.read_text(encoding="utf-8"))):
            for t in p["targets"]:
                used |= check_expr(t["expr"], path.name)
    expected = {
        "voice_turn_latency_ms", "voice_turn_stage_ms", "tool_calls_total", "tool_errors_total",
        "guardrail_blocks_total", "playbook_runs_total", "sessions_total", "ready_workers", "assign_wait_ms",
        "session_start_ms", "worker_cpu_pct", "worker_mem_mb", "session_cost_usd_total",
        "session_minutes_total", "llm_tokens_total",
    }  # fmt: skip
    assert expected <= used, sorted(expected - used)


def test_grafana_provisioning_points_at_the_dashboards() -> None:
    providers = yaml.safe_load((INFRA / "grafana/provisioning/dashboards/dashboards.yaml").read_text("utf-8"))
    assert providers["providers"][0]["options"]["path"] == "/var/lib/grafana/dashboards"
    sources = yaml.safe_load((INFRA / "grafana/provisioning/datasources/datasources.yaml").read_text("utf-8"))
    assert "prometheus" in {s["uid"] for s in sources["datasources"]}
    compose = (INFRA / "docker-compose.yml").read_text(encoding="utf-8")
    assert "./grafana/dashboards:/var/lib/grafana/dashboards" in compose
    assert "./prometheus/alerts.yml:/etc/prometheus/alerts.yml" in compose


def test_dashboard_5_covers_meetings() -> None:
    path = INFRA / "grafana" / "dashboards" / "05-meetings.json"
    d = json.loads(path.read_text(encoding="utf-8"))
    assert d["uid"] == "demoagent-meetings"
    used: set[str] = set()
    for p in panels(d):
        for t in p["targets"]:
            used |= check_expr(t["expr"], path.name)
    # 07-infra-config.md: bots by state, time-to-admit, lobby timeouts, addressed-check rate and confidence.
    assert {
        "meeting_bot_states_total", "meeting_time_to_admit_ms", "meeting_waiting_room_timeouts_total",
        "meeting_addressed_checks_total", "meeting_addressed_confidence", "meeting_joins_total",
        "meeting_commands_total",
    } <= used  # fmt: skip


# ----- alerts -----


def rules() -> list[dict[str, Any]]:
    data = yaml.safe_load(ALERTS.read_text(encoding="utf-8"))
    return [r for g in data["groups"] for r in g["rules"]]


def test_alert_rules_match_the_spec_table() -> None:
    data = yaml.safe_load(ALERTS.read_text(encoding="utf-8"))
    assert all(set(g) <= {"name", "rules", "interval"} and g["name"] for g in data["groups"])
    by_name = {r["alert"]: r for r in rules()}
    assert len(by_name) == len(rules()), "duplicate alert names"
    for name, severity in REQUIRED_ALERTS.items():
        assert name in by_name, f"missing alert {name}"
        rule = by_name[name]
        assert set(rule) <= {"alert", "expr", "for", "labels", "annotations", "keep_firing_for"}, name
        assert rule["labels"]["severity"] == severity, name
        assert rule["annotations"]["summary"], name
        if "for" in rule:
            assert re.fullmatch(r"\d+[smh]", rule["for"]), name
        check_expr(rule["expr"], f"alert {name}")


def test_alert_windows_follow_the_spec() -> None:
    by_name = {r["alert"]: r for r in rules()}
    assert by_name["VoiceLatencyHigh"]["for"] == "10m" and "1500" in by_name["VoiceLatencyHigh"]["expr"]
    assert by_name["NoWarmWorkers"]["for"] == "2m"
    assert by_name["ToolErrorSpike"]["for"] == "10m" and "0.10" in by_name["ToolErrorSpike"]["expr"]
    assert "[15m]" in by_name["LoginFailures"]["expr"] and "> 3" in by_name["LoginFailures"]["expr"]
    assert by_name["ProviderCircuitOpen"]["for"] == "5m"
    assert "300000" in by_name["BriefDelay"]["expr"] and "0.95" in by_name["BriefDelay"]["expr"]
    assert (
        "[30m]" in by_name["MeetingJoinFailures"]["expr"] and "0.20" in by_name["MeetingJoinFailures"]["expr"]
    )


def test_meeting_alerts_parse_and_point_at_dashboard_5() -> None:
    by_name = {r["alert"]: r for r in rules()}
    for name in MEETING_ALERTS | {"MeetingJoinFailures"}:
        rule = by_name[name]
        assert rule["labels"]["severity"] == "warn", name
        assert rule["annotations"]["dashboard"] == "demoagent-meetings", name
        assert rule["annotations"]["runbook"] == "docs/runbooks/meetings.md", name
        check_expr(rule["expr"], f"alert {name}")
    assert (
        "1800" in by_name["MeetingVoiceLatencyHigh"]["expr"]
        and by_name["MeetingVoiceLatencyHigh"]["for"] == "10m"
    )
    assert "status_component" not in by_name["MeetingWaitingRoomTimeouts"]["labels"]


def test_prometheus_loads_the_rules_and_the_collector_keeps_names() -> None:
    prom = yaml.safe_load((INFRA / "prometheus/prometheus.yml").read_text(encoding="utf-8"))
    assert "/etc/prometheus/alerts.yml" in prom["rule_files"]
    collector = yaml.safe_load((INFRA / "otel/collector.yaml").read_text(encoding="utf-8"))
    prw = collector["exporters"]["prometheusremotewrite"]
    assert prw["translation_strategy"] == "UnderscoreEscapingWithoutSuffixes"
