"""`evals` CLI.

    uv run evals run --suite smoke --app fixture --providers fake --out ../reports/<stamp>
    uv run evals run --suite nightly --providers live --parallel 2      # needs LIVE_TESTS=1
    uv run evals baseline --from ../reports --suite nightly
    uv run evals list --suite nightly

Exit codes: 0 all gates passed, 1 a gate failed (regression), 2 usage or environment error.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import os
import sys
import time
from pathlib import Path

from demo_evals import report as rep
from demo_evals import scenarios as sc
from demo_evals.agent_adapter import AgentConfig
from demo_evals.fixture import REPO_ROOT, FixtureUnavailable
from demo_evals.knowledge import KnowledgeBase
from demo_evals.runner import SUPPORTED_APPS, RunContext, run_all, skip_reason

EVALS_DIR = REPO_ROOT / "evals"
DEFAULT_SCENARIOS = EVALS_DIR / "scenarios"
DEFAULT_BASELINE = EVALS_DIR / "baseline.json"
DEFAULT_REPORTS = EVALS_DIR / "reports"


def agent_config(providers: str, env: dict[str, str]) -> AgentConfig:
    if providers == "fake":
        return AgentConfig()
    fast = env.get("LLM_FAST_MODEL", "ollama/qwen3:4b")
    return AgentConfig(
        providers="live",
        fast_model=fast,
        strong_model=env.get("LLM_STRONG_MODEL", fast),
        buyer_model=env.get("EVAL_BUYER_MODEL") or fast,
        ollama_base_url=env.get("OLLAMA_BASE_URL", "http://127.0.0.1:11434"),
        openai_api_key=env.get("OPENAI_API_KEY", ""),
    )


def _parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(
        prog="evals", description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    sub = p.add_subparsers(dest="command", required=True)
    run = sub.add_parser("run", help="run a suite and write report.json + report.md")
    run.add_argument("--suite", required=True)
    run.add_argument("--app", default="fixture")
    run.add_argument("--providers", choices=("fake", "live"), default="fake")
    run.add_argument("--parallel", type=int, default=1)
    run.add_argument("--out", type=Path, default=None)
    run.add_argument("--scenarios", type=Path, default=DEFAULT_SCENARIOS)
    run.add_argument("--baseline", type=Path, default=DEFAULT_BASELINE)
    run.add_argument("--only", default="", help="comma-separated scenario ids or set names")
    base = sub.add_parser("baseline", help="update evals/baseline.json from the latest report of a suite")
    base.add_argument("--from", dest="reports", type=Path, default=DEFAULT_REPORTS)
    base.add_argument("--suite", default="nightly")
    base.add_argument("--baseline", type=Path, default=DEFAULT_BASELINE)
    ls = sub.add_parser("list", help="list the scenarios of a suite")
    ls.add_argument("--suite", required=True)
    ls.add_argument("--scenarios", type=Path, default=DEFAULT_SCENARIOS)
    return p


def cmd_run(args: argparse.Namespace, env: dict[str, str]) -> int:
    if args.app not in SUPPORTED_APPS:
        print(f"error: app '{args.app}' has no eval driver (supported: {', '.join(sorted(SUPPORTED_APPS))})")
        return 2
    if args.providers == "live" and env.get("LIVE_TESTS") != "1":
        print("error: live providers need LIVE_TESTS=1 (hard rule 11)")
        return 2
    only = tuple(x.strip() for x in args.only.split(",") if x.strip())
    selected = sc.select(sc.load_all(args.scenarios), args.suite, only)
    if not selected:
        print(f"error: no scenarios in suite '{args.suite}'")
        return 2
    ctx = RunContext(cfg=agent_config(args.providers, env))
    for app in {s.app for s in selected}:
        ctx.knowledge[app] = KnowledgeBase.load(args.scenarios / "knowledge" / f"{app}.yaml")
    started = rep.now_iso()
    try:
        results = asyncio.run(run_all(selected, ctx, args.parallel))
    except FixtureUnavailable as exc:
        print(f"error: {exc}")
        return 2
    report = rep.Report(suite=args.suite, providers=args.providers, started_at=started, results=results)
    rep.evaluate_gates(report, rep.load_baseline(args.baseline))
    out = args.out or DEFAULT_REPORTS / time.strftime("%Y%m%d-%H%M%S")
    json_path, md_path = rep.write(report, out)
    for r in results:
        print(f"{r.status.upper():5} {r.id}" + (f"  - {r.reason}" if r.reason else ""))
    for g in report.gates:
        print(f"gate {g.name}: {'ok' if g.ok else 'FAILED'} ({g.detail})")
    print(f"report: {md_path}\njson:   {json_path}")
    return 0 if report.ok else 1


def cmd_baseline(args: argparse.Namespace) -> int:
    latest = rep.latest_report(args.reports, args.suite)
    if latest is None:
        print(f"error: no report for suite '{args.suite}' under {args.reports}")
        return 2
    data = json.loads(latest.read_text(encoding="utf-8"))
    new = rep.updated_baseline(rep.load_baseline(args.baseline), data)
    args.baseline.write_text(json.dumps(new, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    print(f"baseline {rep.baseline_key(data['suite'], data['providers'])} <- {latest}")
    return 0


def cmd_list(args: argparse.Namespace) -> int:
    for s in sc.select(sc.load_all(args.scenarios), args.suite):
        reason = skip_reason(s)
        print(f"{s.id:48} {s.set:14} {'skip: ' + reason if reason else ''}")
    return 0


def _utf8_console() -> None:
    """Scenario ids and failure reasons in 26 languages must not crash a cp1252 console (Windows)."""
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="backslashreplace")


def main(argv: list[str] | None = None) -> int:
    _utf8_console()
    args = _parser().parse_args(argv)
    env = dict(os.environ)
    if args.command == "run":
        return cmd_run(args, env)
    if args.command == "baseline":
        return cmd_baseline(args)
    return cmd_list(args)


if __name__ == "__main__":
    sys.exit(main())
