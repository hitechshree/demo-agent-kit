"""Alert routing and the status page hook (infra/alertmanager, task 3.7, ADR 0029).

`amtool` is not installable through a package manager on the build machine, so CI runs
`amtool check-config` and `amtool config routes test` in the official image (.github/workflows/ci.yml,
job `alerting`). These tests parse the YAML, check that no secret or vendor URL is inline, and walk the
routing tree with a small re-implementation of Alertmanager's matching to pin where each alert goes.
"""

from __future__ import annotations

import re
from functools import cache
from pathlib import Path
from typing import Any

import promql_parser
import pytest
import yaml

REPO = Path(__file__).resolve().parents[4]
INFRA = REPO / "infra"
AM_CONFIG = INFRA / "alertmanager" / "alertmanager.yml"
SECRETS_EXAMPLE = INFRA / "alertmanager" / "secrets.example"
ALERTS = INFRA / "prometheus" / "alerts.yml"
META_ALERTS = INFRA / "prometheus" / "meta-alerts.yml"
SECRETS_DIR = "/etc/alertmanager/secrets/"
MATCHER = re.compile(r'^\s*([A-Za-z_][A-Za-z0-9_]*)\s*(=~|!~|!=|=)\s*"(.*)"\s*$')
DURATION = re.compile(r"^\d+[smhd]$")
STATUS_IMPACTS = {"degraded_performance", "partial_outage", "major_outage"}
STATUS_COMPONENTS = {"live-demos", "meeting-bot", "sales-briefs"}
INLINE_SECRET_KEYS = {"url", "api_url", "routing_key", "service_key", "api_key", "token", "password"}


@cache
def am() -> dict[str, Any]:
    data: dict[str, Any] = yaml.safe_load(AM_CONFIG.read_text(encoding="utf-8"))
    return data


def rules(path: Path) -> list[dict[str, Any]]:
    data = yaml.safe_load(path.read_text(encoding="utf-8"))
    return [r for g in data["groups"] for r in g["rules"]]


def all_rules() -> list[dict[str, Any]]:
    return rules(ALERTS) + rules(META_ALERTS)


def matches(matcher: str, labels: dict[str, str]) -> bool:
    m = MATCHER.match(matcher)
    assert m, f"unparsable matcher {matcher!r}"
    name, op, value = m.groups()
    actual = labels.get(name, "")
    if op == "=":
        return actual == value
    if op == "!=":
        return actual != value
    hit = re.fullmatch(value, actual) is not None  # Alertmanager regex matchers are anchored
    return hit if op == "=~" else not hit


def route_receivers(route: dict[str, Any], labels: dict[str, str]) -> list[str]:
    """Receivers an alert reaches: depth-first, first matching child wins unless it sets `continue`."""
    found: list[str] = []
    for child in route.get("routes", []):
        if all(matches(m, labels) for m in child.get("matchers", [])):
            found.extend(route_receivers(child, labels))
            if not child.get("continue", False):
                return found
    return found or [route["receiver"]]


def receivers_for(labels: dict[str, str]) -> list[str]:
    return route_receivers(am()["route"], labels)


def walk_routes(route: dict[str, Any]) -> list[dict[str, Any]]:
    out = [route]
    for child in route.get("routes", []):
        out.extend(walk_routes(child))
    return out


def walk_values(node: Any, path: str = "") -> list[tuple[str, Any]]:
    if isinstance(node, dict):
        return [kv for k, v in node.items() for kv in walk_values(v, f"{path}.{k}")]
    if isinstance(node, list):
        return [kv for i, v in enumerate(node) for kv in walk_values(v, f"{path}[{i}]")]
    return [(path, node)]


# ----- structure -----


def test_config_parses_and_every_route_names_a_defined_receiver() -> None:
    config = am()
    assert set(config) <= {"global", "route", "receivers", "inhibit_rules", "templates", "time_intervals"}
    names = [r["name"] for r in config["receivers"]]
    assert len(names) == len(set(names)), "duplicate receiver names"
    for route in walk_routes(config["route"]):
        assert route["receiver"] in names, route
        for matcher in route.get("matchers", []):
            assert MATCHER.match(matcher), matcher
        for key in ("group_wait", "group_interval", "repeat_interval"):
            if key in route:
                assert DURATION.match(route[key]), f"{key}={route[key]}"
    assert "matchers" not in config["route"], "the root route must catch everything"


def test_no_secret_or_vendor_url_is_inline() -> None:
    for path, value in walk_values(am()):
        key = path.rsplit(".", 1)[-1]
        assert key not in INLINE_SECRET_KEYS, f"{path}: use {key}_file under {SECRETS_DIR}"
        if key.endswith("_file"):
            assert isinstance(value, str) and value.startswith(SECRETS_DIR), path
            assert (SECRETS_EXAMPLE / value.removeprefix(SECRETS_DIR)).is_file(), f"{path}: no example file"
    assert not re.search(r"https?://", AM_CONFIG.read_text(encoding="utf-8").split("receivers:", 1)[1])


def test_example_secret_files_are_placeholders() -> None:
    files = sorted(SECRETS_EXAMPLE.iterdir())
    assert files
    for f in files:
        text = f.read_text(encoding="utf-8").strip()
        url_host = re.match(r"https?://([^/]+)", text)
        assert "REPLACE" in text or (url_host and url_host.group(1).endswith(".invalid")), f.name
        if url_host:
            assert url_host.group(1).endswith(".invalid"), f"{f.name}: example must not point at a real host"


def test_the_secrets_directory_is_gitignored() -> None:
    ignored = (REPO / ".gitignore").read_text(encoding="utf-8").splitlines()
    assert "/run/" in ignored


# ----- rules feeding the routes -----


def test_every_alert_has_a_routable_severity_and_a_runbook() -> None:
    for rule in all_rules():
        name = rule["alert"]
        severity = rule["labels"]["severity"]
        assert severity in {"page", "warn", "none"}, name
        if severity == "none":
            assert name == "Watchdog", f"{name}: only the heartbeat may skip on-call"
        runbook = rule["annotations"].get("runbook", "")
        assert runbook.startswith("docs/runbooks/"), f"{name}: runbook {runbook!r}"
        assert (REPO / runbook).is_file(), f"{name}: runbook {runbook} does not exist"


def test_status_labels_use_the_shared_vocabulary() -> None:
    labelled = [r for r in all_rules() if "status_component" in r["labels"]]
    assert labelled, "no alert reaches the status page"
    for rule in all_rules():
        labels = rule["labels"]
        assert ("status_component" in labels) == ("status_impact" in labels), rule["alert"]
        if "status_component" in labels:
            assert labels["status_component"] in STATUS_COMPONENTS, rule["alert"]
            assert labels["status_impact"] in STATUS_IMPACTS, rule["alert"]
    # Per-tenant problems never go on the public status page.
    assert all("status_component" not in r["labels"] for r in all_rules() if r["alert"] == "LoginFailures")


def test_meta_alert_expressions_parse() -> None:
    for rule in rules(META_ALERTS):
        try:
            promql_parser.parse(rule["expr"])
        except Exception as exc:
            pytest.fail(f"{rule['alert']}: invalid PromQL ({exc})")
        if "for" in rule:
            assert DURATION.match(rule["for"]), rule["alert"]


# ----- where each alert goes -----


@pytest.mark.parametrize(
    ("labels", "expected"),
    [
        ({"alertname": "Watchdog", "severity": "none"}, ["heartbeat"]),
        (
            {
                "alertname": "VoiceLatencyHigh",
                "severity": "page",
                "status_component": "live-demos",
                "status_impact": "degraded_performance",
            },
            ["statuspage", "oncall-page"],
        ),
        (
            {"alertname": "LoginFailures", "severity": "warn", "notify_tenant_admins": "true", "app_id": "a"},
            ["tenant-admins", "oncall-warn"],
        ),
        ({"alertname": "ProviderCircuitOpen", "severity": "warn", "provider": "openai"}, ["oncall-warn"]),
        ({"alertname": "SomethingNew"}, ["oncall-warn"]),
    ],
)
def test_routing_examples(labels: dict[str, str], expected: list[str]) -> None:
    assert receivers_for(labels) == expected


def test_every_defined_alert_reaches_on_call_or_the_heartbeat() -> None:
    for rule in all_rules():
        labels = {"alertname": rule["alert"], **{k: str(v) for k, v in rule["labels"].items()}}
        got = receivers_for(labels)
        if rule["alert"] == "Watchdog":
            assert got == ["heartbeat"]
            continue
        target = "oncall-page" if labels["severity"] == "page" else "oncall-warn"
        assert got[-1] == target, f"{rule['alert']}: {got}"
        assert ("statuspage" in got) == ("status_component" in labels), rule["alert"]


def test_the_matcher_helper_follows_alertmanager_semantics() -> None:
    assert matches('a = "x"', {"a": "x"}) and not matches('a = "x"', {})
    assert matches('a != "x"', {}) and not matches('a != "x"', {"a": "x"})
    assert matches('a =~ ".+"', {"a": "y"}) and not matches('a =~ ".+"', {})
    assert matches('a !~ "x|y"', {"a": "z"}) and not matches('a !~ "x|y"', {"a": "x"})
    assert matches('a !~ "x|y"', {"a": "xy"}), "regex matchers are anchored"


# ----- wiring -----


def test_prometheus_sends_to_alertmanager_and_loads_the_meta_rules() -> None:
    prom = yaml.safe_load((INFRA / "prometheus/prometheus.yml").read_text(encoding="utf-8"))
    targets = [
        t
        for am_cfg in prom["alerting"]["alertmanagers"]
        for sc in am_cfg["static_configs"]
        for t in sc["targets"]
    ]
    assert targets == ["alertmanager:9093"]
    assert "/etc/prometheus/meta-alerts.yml" in prom["rule_files"]
    assert "alertmanager" in {j["job_name"] for j in prom["scrape_configs"]}


def test_compose_runs_alertmanager_with_its_config_and_secret_files() -> None:
    compose = yaml.safe_load((INFRA / "docker-compose.yml").read_text(encoding="utf-8"))
    service = compose["services"]["alertmanager"]
    assert re.fullmatch(r"prom/alertmanager:v\d+\.\d+\.\d+", service["image"]), "pin an exact tag"
    volumes = service["volumes"]
    assert "./alertmanager/alertmanager.yml:/etc/alertmanager/alertmanager.yml:ro" in volumes
    assert f"../run/secrets/alertmanager:{SECRETS_DIR.rstrip('/')}:ro" in volumes
    assert "--config.file=/etc/alertmanager/alertmanager.yml" in service["command"]
    prometheus = compose["services"]["prometheus"]
    assert "./prometheus/meta-alerts.yml:/etc/prometheus/meta-alerts.yml:ro" in prometheus["volumes"]
    assert "alertmanager" in prometheus["depends_on"]
