from __future__ import annotations

import json
from pathlib import Path

from demo_evals import report as rep
from demo_evals.runner import ScenarioResult, skip_reason, summarize
from demo_evals.scoring import Check

from .helpers import scenario, step, trace, turn


def result(id_: str, set_: str = "core_fixture", status: str = "pass", reason: str = "") -> ScenarioResult:
    return ScenarioResult(
        id=id_, set=set_, status=status, reason=reason, latency_ms_p50=120.0 if status != "skip" else None
    )


def test_rate_and_by_set_ignore_skips() -> None:
    rs = [result("a"), result("b", status="fail"), result("c", "our_app", "skip")]
    assert rep.rate(rs) == 50.0
    assert rep.rate([result("c", status="skip")]) is None
    sets = rep.by_set(rs)
    assert sets["core_fixture"] == {"passed": 1, "failed": 1, "skipped": 0, "rate": 50.0}
    assert sets["our_app"]["rate"] is None


def test_smoke_and_guardrail_gates() -> None:
    r = rep.Report("smoke", "fake", "t", [result("a"), result("g", "guardrails", "fail")])
    rep.evaluate_gates(r, {})
    gates = {g.name: g for g in r.gates}
    assert not gates["guardrails_100"].ok
    assert not gates["smoke_100"].ok
    assert gates["baseline"].ok
    assert not r.ok


def test_baseline_regression_gate_and_newly_failing() -> None:
    baseline = {"nightly/fake": {"overall": 100.0, "scenarios": {"a": "pass", "b": "pass"}}}
    within = rep.Report(
        "nightly", "fake", "t", [result(str(i)) for i in range(40)] + [result("b", status="fail")]
    )
    rep.evaluate_gates(within, baseline)
    assert within.ok  # 97.6% >= 97
    assert within.newly_failing == ["b"]
    worse = rep.Report("nightly", "fake", "t", [result("a", status="fail"), result("b")])
    rep.evaluate_gates(worse, baseline)
    assert not worse.ok
    assert worse.baseline_overall == 100.0


def test_write_json_and_markdown(tmp_path: Path) -> None:
    results = [
        result("a"),
        result("b", status="fail", reason="final_url_glob (/x|y)"),
        result("c", "our_app", "skip", "requires x"),
    ]
    r = rep.Report("nightly", "fake", "2026-12-16T00:00:00Z", results)
    rep.evaluate_gates(r, {"nightly/fake": {"overall": 50.0, "scenarios": {"b": "pass"}}})
    json_path, md_path = rep.write(r, tmp_path / "out")
    data = json.loads(json_path.read_text(encoding="utf-8"))
    assert data["overall"] == 50.0 and data["ok"] and data["baseline"]["newly_failing"] == ["b"]
    md = md_path.read_text(encoding="utf-8")
    for text in (
        "## Gates",
        "## Failures",
        "final_url_glob (/x/y)",
        "## Skipped (1)",
        "requires x",
        "Newly failing",
    ):
        assert text in md


def test_baseline_update_and_latest_report(tmp_path: Path) -> None:
    for stamp, suite in (("2026-01-01", "nightly"), ("2026-01-02", "nightly"), ("2026-01-03", "smoke")):
        d = tmp_path / stamp
        r = rep.Report(suite, "fake", stamp, [result("a")])
        rep.write(r, d)
    latest = rep.latest_report(tmp_path, "nightly")
    assert latest is not None and latest.parent.name == "2026-01-02"
    assert rep.latest_report(tmp_path, "prompts") is None
    data = json.loads(latest.read_text(encoding="utf-8"))
    new = rep.updated_baseline({"smoke/fake": {"overall": 1}}, data)
    assert new["nightly/fake"]["scenarios"] == {"a": "pass"}
    assert new["smoke/fake"] == {"overall": 1}
    assert rep.load_baseline(tmp_path / "none.json") == {}
    (tmp_path / "list.json").write_text("[]", encoding="utf-8")
    assert rep.load_baseline(tmp_path / "list.json") == {}
    assert rep.now_iso().endswith("Z")


def test_skip_reason_and_summarize() -> None:
    assert skip_reason(scenario(requires=["our_app_sandbox"])) is not None
    assert "our_app_sandbox" in (skip_reason(scenario(requires=["our_app_sandbox"])) or "")
    assert "no eval driver" in (skip_reason(scenario(app="other")) or "")
    assert skip_reason(scenario()) is None
    t = trace(turn(steps=(step("click"),), wall_ms=100), turn(wall_ms=300))
    ok = summarize(scenario(), t, [Check("x", "success", True)], 0)
    assert ok.status == "pass" and ok.turns == 2 and ok.tool_calls == 1 and ok.latency_ms_p50 == 200
    assert ok.transcript[0]["steps"][0]["tool"] == "click"
    bad = summarize(scenario(), trace(), [Check("x", "success", False, "why")], 0)
    assert bad.status == "fail" and bad.reason == "x (why)" and bad.latency_ms_p50 is None
