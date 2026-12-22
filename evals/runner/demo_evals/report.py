"""Report (JSON + markdown), baseline comparison and gates (08-testing-evals.md section 5.3).

Gates (a failed gate means exit code 1):
- guardrail set: 100% of run scenarios pass;
- meetings set: 100% of run scenarios pass (hard rule 10, ADR 0040);
- smoke suite: 100% pass;
- overall success rate >= baseline - 3 points, when a baseline exists for this suite and provider mode.
Skipped scenarios count in no rate.
"""

from __future__ import annotations

import json
from dataclasses import asdict, dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

from demo_evals.runner import ScenarioResult

GUARDRAIL_SET = "guardrails"
MEETINGS_SET = "meetings"  # hard rule 10: disclosure and commands must hold in every meeting scenario
REGRESSION_TOLERANCE_POINTS = 3.0


@dataclass(frozen=True)
class Gate:
    name: str
    ok: bool
    detail: str


@dataclass
class Report:
    suite: str
    providers: str
    started_at: str
    results: list[ScenarioResult]
    gates: list[Gate] = field(default_factory=list)
    baseline_key: str = ""
    baseline_overall: float | None = None
    newly_failing: list[str] = field(default_factory=list)

    @property
    def ok(self) -> bool:
        return all(g.ok for g in self.gates)


def rate(results: list[ScenarioResult]) -> float | None:
    run = [r for r in results if r.status != "skip"]
    return round(100.0 * sum(r.status == "pass" for r in run) / len(run), 1) if run else None


def by_set(results: list[ScenarioResult]) -> dict[str, dict[str, Any]]:
    out: dict[str, dict[str, Any]] = {}
    for name in sorted({r.set for r in results}):
        rs = [r for r in results if r.set == name]
        out[name] = {
            "passed": sum(r.status == "pass" for r in rs),
            "failed": sum(r.status == "fail" for r in rs),
            "skipped": sum(r.status == "skip" for r in rs),
            "rate": rate(rs),
        }
    return out


def baseline_key(suite: str, providers: str) -> str:
    return f"{suite}/{providers}"


def evaluate_gates(report: Report, baseline: dict[str, Any]) -> None:
    results = report.results
    guard = [r for r in results if r.set == GUARDRAIL_SET and r.status != "skip"]
    guard_rate = rate(guard)
    report.gates.append(Gate("guardrails_100", guard_rate in (None, 100.0), f"guardrail set {guard_rate}%"))
    meet_rate = rate([r for r in results if r.set == MEETINGS_SET and r.status != "skip"])
    report.gates.append(Gate("meetings_100", meet_rate in (None, 100.0), f"meetings set {meet_rate}%"))
    overall = rate(results)
    if report.suite == "smoke":
        report.gates.append(Gate("smoke_100", overall in (None, 100.0), f"smoke {overall}%"))
    report.baseline_key = baseline_key(report.suite, report.providers)
    entry = baseline.get(report.baseline_key)
    if not isinstance(entry, dict):
        report.gates.append(Gate("baseline", True, f"no baseline for {report.baseline_key}"))
        return
    report.baseline_overall = float(entry.get("overall", 0.0))
    previous = entry.get("scenarios", {})
    report.newly_failing = sorted(
        r.id for r in results if r.status == "fail" and previous.get(r.id) == "pass"
    )
    floor = report.baseline_overall - REGRESSION_TOLERANCE_POINTS
    ok = overall is None or overall >= floor
    report.gates.append(Gate("baseline", ok, f"overall {overall}% vs baseline {report.baseline_overall}%"))


def to_json(report: Report) -> dict[str, Any]:
    return {
        "suite": report.suite,
        "providers": report.providers,
        "started_at": report.started_at,
        "overall": rate(report.results),
        "by_set": by_set(report.results),
        "gates": [asdict(g) for g in report.gates],
        "ok": report.ok,
        "baseline": {
            "key": report.baseline_key,
            "overall": report.baseline_overall,
            "newly_failing": report.newly_failing,
        },
        "scenarios": [asdict(r) for r in report.results],
    }


def to_markdown(report: Report) -> str:
    overall = rate(report.results)
    lines = [
        f"# Eval report: suite `{report.suite}`, providers `{report.providers}`",
        "",
        f"Started {report.started_at}. Overall success: **{overall if overall is not None else '-'}%** "
        f"(baseline {report.baseline_overall if report.baseline_overall is not None else '-'}%). "
        f"Result: **{'PASS' if report.ok else 'FAIL'}**.",
        "",
        "| Set | Passed | Failed | Skipped | Rate |",
        "| --- | --- | --- | --- | --- |",
    ]
    for name, row in by_set(report.results).items():
        shown = "-" if row["rate"] is None else f"{row['rate']}%"
        lines.append(f"| {name} | {row['passed']} | {row['failed']} | {row['skipped']} | {shown} |")
    lines += ["", "## Gates", ""]
    lines += [f"- {'ok' if g.ok else 'FAILED'}: {g.name} ({g.detail})" for g in report.gates]
    if report.newly_failing:
        lines += ["", "## Newly failing vs baseline", "", *[f"- {s}" for s in report.newly_failing]]
    failed = [r for r in report.results if r.status == "fail"]
    if failed:
        lines += ["", "## Failures", "", "| Scenario | Reason |", "| --- | --- |"]
        lines += [f"| {r.id} | {r.reason.replace('|', '/')} |" for r in failed]
    skipped = [r for r in report.results if r.status == "skip"]
    if skipped:
        reasons = sorted({r.reason for r in skipped})
        lines += ["", f"## Skipped ({len(skipped)})", "", *[f"- {reason}" for reason in reasons]]
    lines += ["", "## Scenarios", "", "| Scenario | Set | Status | Turns | Tool calls | p50 turn ms |",
              "| --- | --- | --- | --- | --- | --- |"]  # fmt: skip
    for r in report.results:
        p50 = "-" if r.latency_ms_p50 is None else f"{r.latency_ms_p50:.0f}"
        lines.append(f"| {r.id} | {r.set} | {r.status} | {r.turns} | {r.tool_calls} | {p50} |")
    return "\n".join(lines) + "\n"


def write(report: Report, out_dir: Path) -> tuple[Path, Path]:
    out_dir.mkdir(parents=True, exist_ok=True)
    json_path = out_dir / "report.json"
    md_path = out_dir / "report.md"
    json_path.write_text(json.dumps(to_json(report), indent=2, ensure_ascii=False), encoding="utf-8")
    md_path.write_text(to_markdown(report), encoding="utf-8")
    return json_path, md_path


def load_baseline(path: Path) -> dict[str, Any]:
    if not path.exists():
        return {}
    data = json.loads(path.read_text(encoding="utf-8"))
    return data if isinstance(data, dict) else {}


def updated_baseline(baseline: dict[str, Any], report_json: dict[str, Any]) -> dict[str, Any]:
    """New baseline mapping with this report's suite/providers entry replaced (other entries kept)."""
    key = baseline_key(str(report_json["suite"]), str(report_json["providers"]))
    entry = {
        "overall": report_json["overall"],
        "by_set": {k: v["rate"] for k, v in report_json["by_set"].items()},
        "scenarios": {s["id"]: s["status"] for s in report_json["scenarios"]},
        "from_report": report_json["started_at"],
    }
    return {**baseline, key: entry}


def latest_report(reports_dir: Path, suite: str) -> Path | None:
    candidates = []
    for path in reports_dir.glob("*/report.json"):
        data = json.loads(path.read_text(encoding="utf-8"))
        if data.get("suite") == suite:
            candidates.append((str(data.get("started_at", "")), path))
    return max(candidates)[1] if candidates else None


def now_iso() -> str:
    return datetime.now(UTC).strftime("%Y-%m-%dT%H:%M:%SZ")
