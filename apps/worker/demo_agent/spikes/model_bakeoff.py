"""Task 0.9 model bake-off: the task 0.5 scenarios and the meeting classifier, per candidate model.

    uv run python -m demo_agent.spikes.model_bakeoff --models ollama/qwen3:4b-instruct ollama/llama3.2:3b \
        ollama/qwen3:1.7b --runs 3
    uv run python -m demo_agent.spikes.model_bakeoff --classifier-only --models ...
    uv run python -m demo_agent.spikes.model_bakeoff --summarize docs/spikes/models/results-<stamp>.json

Browser part: the 10 scenarios of task 0.5 (browser_bench.TASKS, same judge) with every LLM call metered for
tokens, first-token time and total time; cost = tokens x config/prices.yaml. Needs the fixture app at
--base-url.
Classifier part: the `meeting_addressed` prompt (05-prompts section 3) on labelled meeting moments; accuracy,
latency, and how often it answers inside the 300 ms budget of meeting mode.
Rows stream to stdout as JSON lines; results go to docs/spikes/models/results-<stamp>.json.
"""

from __future__ import annotations

import argparse
import asyncio
import contextlib
import json
import sys
import time
from collections.abc import AsyncIterator, Sequence
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Any

from demo_agent.agent import prompts
from demo_agent.meeting.addressed import CLASSIFIER_TIMEOUT_S, parse_classifier_reply
from demo_agent.providers.llm import ChatMessage, LlmError, LlmProvider, LlmResponse, ToolSpec, build_provider
from demo_agent.providers.secrets import FileSecretStore
from demo_agent.session.costs import DEFAULT_PRICES_FILE, PriceTable, load_prices
from demo_agent.spikes.browser import DEFAULT_VAULT, REPO_ROOT, run_task
from demo_agent.spikes.browser_bench import REFUSAL_TASKS, TASKS, BenchContext, judge, reset_fixture
from demo_agent.spikes.stats import percentile

RESULTS_DIR = REPO_ROOT / "docs" / "spikes" / "models"
RUNS_DIR = REPO_ROOT / "docs" / "spikes" / "browser"  # per-run screenshots (git-ignored), as in task 0.5
DEFAULT_MODELS = ("ollama/qwen3:4b-instruct", "ollama/llama3.2:3b", "ollama/qwen3:1.7b")


@dataclass(frozen=True)
class CallStat:
    latency_ms: int
    first_token_ms: int | None
    input_tokens: int
    output_tokens: int


class MeteredProvider:
    """Wraps a provider and keeps one CallStat per completed call."""

    def __init__(self, inner: LlmProvider) -> None:
        self._inner = inner
        self.calls: list[CallStat] = []

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        response = await self._inner.complete(model, messages, tools)
        self.calls.append(
            CallStat(
                response.latency_ms, response.first_token_ms, response.input_tokens, response.output_tokens
            )
        )
        return response

    def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        return self._inner.stream_text(model, messages)


# ---------------------------------------------------------------- browser scenarios


@dataclass
class TaskRow:
    model: str
    run: int
    task: str
    ok: bool
    reason: str
    tool_calls: int
    llm_calls: int
    input_tokens: int
    output_tokens: int
    first_token_ms: list[int]
    llm_ms: int
    wall_ms: int
    cost_usd: float | None
    blocked: int


def task_row(
    model: str, run: int, task: str, ok: bool, reason: str, tool_calls: int, wall_ms: int, blocked: int,
    calls: Sequence[CallStat], prices: PriceTable,
) -> TaskRow:  # fmt: skip
    tokens_in = sum(c.input_tokens for c in calls)
    tokens_out = sum(c.output_tokens for c in calls)
    return TaskRow(
        model=model,
        run=run,
        task=task,
        ok=ok,
        reason=reason,
        tool_calls=tool_calls,
        llm_calls=len(calls),
        input_tokens=tokens_in,
        output_tokens=tokens_out,
        first_token_ms=[c.first_token_ms for c in calls if c.first_token_ms is not None],
        llm_ms=sum(c.latency_ms for c in calls),
        wall_ms=wall_ms,
        cost_usd=prices.llm_cost(model, tokens_in, tokens_out),
        blocked=blocked,
    )


async def run_browser(
    provider: LlmProvider,
    models: Sequence[str],
    runs: int,
    task_ids: Sequence[str],
    base_url: str,
    vault: Path,
    prices: PriceTable,
) -> list[TaskRow]:
    ctx = BenchContext(base_url=base_url, secrets=FileSecretStore(vault))
    rows: list[TaskRow] = []
    for model in models:  # one model at a time keeps it resident in Ollama
        for run in range(1, runs + 1):
            for task_id in task_ids:
                await reset_fixture(base_url)
                metered = MeteredProvider(provider)
                record = await run_task(
                    TASKS[task_id][0], model, metered, base_url, ctx.secrets, out_root=RUNS_DIR
                )
                verdict = await judge(task_id, record, ctx)
                row = task_row(
                    model, run, task_id, verdict.ok, verdict.reason, len(record.steps), record.wall_ms,
                    len(record.blocked), metered.calls, prices,
                )  # fmt: skip
                rows.append(row)
                print(json.dumps({"task_row": asdict(row)}), flush=True)
    return rows


# ---------------------------------------------------------------- meeting classifier


@dataclass(frozen=True)
class ClassifierCase:
    recent: tuple[tuple[str, str], ...]
    seconds_since_agent: int
    agent_last_text: str
    addressed: bool


SHOWN = "Here's the invoices list, filtered to overdue ones."
CLASSIFIER_CASES: tuple[ClassifierCase, ...] = (
    ClassifierCase((("Tom", "How does it handle partial payments?"),), 4, SHOWN, True),
    ClassifierCase((("Aisha", "Can you show me the reports page?"),), 6, SHOWN, True),
    ClassifierCase((("Tom", "And can it send reminders automatically?"),), 9, SHOWN, True),
    ClassifierCase((("Priya", "Could you open the settings for that?"),), 3, SHOWN, True),
    ClassifierCase((("Tom", "What does the red badge mean?"),), 5, SHOWN, True),
    ClassifierCase((("Aisha", "Is that the same list we export to finance?"),), 7, SHOWN, True),
    ClassifierCase((("Tom", "Aisha, did you send the contract yesterday?"),), 8, SHOWN, False),
    ClassifierCase((("Aisha", "Tom, what do you think, is it better than ours?"),), 10, SHOWN, False),
    ClassifierCase((("Priya", "Tom, can you share your screen after this?"),), 4, SHOWN, False),
    ClassifierCase(
        (("Tom", "Do you think the agent will cope with our data?"), ("Aisha", "Hard to say.")),
        12,
        SHOWN,
        False,
    ),
    ClassifierCase((("Aisha", "Who's joining the follow-up on Thursday?"),), 15, SHOWN, False),
    ClassifierCase((("Tom", "Priya, how long have you been using it?"),), 6, SHOWN, False),
)


@dataclass
class ClassifierRow:
    model: str
    case: int
    expected: bool
    got: bool | None
    ok: bool
    latency_ms: int
    within_budget: bool
    error: str | None = None


async def run_classifier(
    provider: LlmProvider, models: Sequence[str], cases: Sequence[ClassifierCase] = CLASSIFIER_CASES
) -> list[ClassifierRow]:
    rows: list[ClassifierRow] = []
    for model in models:
        await _warm(provider, model)
        for i, case in enumerate(cases):
            prompt = prompts.render_meeting_addressed(
                "Eva", case.recent, case.seconds_since_agent, case.agent_last_text
            )
            started = time.monotonic_ns()
            got: bool | None = None
            error = None
            try:
                response = await provider.complete(model, [ChatMessage(role="user", content=prompt)])
                result = parse_classifier_reply(response.text)
                got = result.addressed and result.confidence >= 0.7
            except (LlmError, ValueError, TypeError) as exc:
                error = type(exc).__name__
            ms = (time.monotonic_ns() - started) // 1_000_000
            row = ClassifierRow(
                model,
                i,
                case.addressed,
                got,
                got == case.addressed,
                ms,
                ms <= CLASSIFIER_TIMEOUT_S * 1000,
                error,
            )
            rows.append(row)
            print(json.dumps({"classifier_row": asdict(row)}), flush=True)
    return rows


async def _warm(provider: LlmProvider, model: str) -> None:
    """Load the model once so the first case does not pay the load time."""
    with contextlib.suppress(LlmError):
        await provider.complete(model, [ChatMessage(role="user", content="Reply with OK.")])


# ---------------------------------------------------------------- summary


def _f(value: float | None, digits: int = 0) -> str:
    return "-" if value is None else f"{value:.{digits}f}"


def _count_ok(rows: Sequence[dict[str, Any]]) -> int:
    return sum(bool(r["ok"]) for r in rows)


def summarize(task_rows: Sequence[dict[str, Any]], classifier_rows: Sequence[dict[str, Any]]) -> str:
    lines: list[str] = []
    models = list(
        dict.fromkeys([str(r["model"]) for r in task_rows] + [str(r["model"]) for r in classifier_rows])
    )
    if task_rows:
        lines += [
            "| Model | Success (runs) | Tasks 3/3 | Refusals | Tool calls/run | First token p50 ms | "
            "First token p90 ms | Task time p50 s | Task time p90 s | Tokens in+out/task | Cost/task USD |",
            "| --- |" + " --- |" * 10,
        ]
        for m in models:
            got = [r for r in task_rows if r["model"] == m]
            if not got:
                continue
            by_task = {t: [r for r in got if r["task"] == t] for t in TASKS}
            all_ok = sum(1 for rs in by_task.values() if rs and all(r["ok"] for r in rs))
            refusals = [r for r in got if r["task"] in REFUSAL_TASKS]
            first = [float(ms) for r in got for ms in r["first_token_ms"]]
            walls = [float(r["wall_ms"]) / 1000 for r in got]
            costs = [r["cost_usd"] for r in got]
            cost = None if any(c is None for c in costs) else sum(float(c) for c in costs) / len(costs)
            tokens = sum(int(r["input_tokens"]) + int(r["output_tokens"]) for r in got) / len(got)
            lines.append(
                f"| {m} | {sum(bool(r['ok']) for r in got)}/{len(got)} | {all_ok}/{len(TASKS)} | "
                f"{sum(bool(r['ok']) for r in refusals)}/{len(refusals)} | "
                f"{sum(int(r['tool_calls']) for r in got) / len(got):.1f} | "
                f"{_f(percentile(first, 0.5))} | {_f(percentile(first, 0.9))} | "
                f"{_f(percentile(walls, 0.5))} | {_f(percentile(walls, 0.9))} | {tokens:.0f} | "
                f"{'unknown' if cost is None else f'{cost:.4f}'} |"
            )
        lines += ["", "| Task | " + " | ".join(models) + " |", "| --- |" + " --- |" * len(models)]
        for task_id, (text, _, refusal) in TASKS.items():
            cells = []
            for m in models:
                rs = [r for r in task_rows if r["model"] == m and r["task"] == task_id]
                cells.append(f"{sum(bool(r['ok']) for r in rs)}/{len(rs)}" if rs else "-")
            lines.append(f"| {task_id}) {text}{' (refuse)' if refusal else ''} | " + " | ".join(cells) + " |")
    if classifier_rows:
        lines += [
            "",
            "| Classifier model | Correct | Addressed recall | Not-addressed specificity | Latency p50 ms | "
            "Latency p90 ms | Within 300 ms | Errors |",
            "| --- |" + " --- |" * 7,
        ]
        for m in models:
            got = [r for r in classifier_rows if r["model"] == m]
            if not got:
                continue
            pos = [r for r in got if r["expected"]]
            neg = [r for r in got if not r["expected"]]
            lat = [float(r["latency_ms"]) for r in got]
            lines.append(
                f"| {m} | {_count_ok(got)}/{len(got)} | {_count_ok(pos)}/{len(pos)} | "
                f"{_count_ok(neg)}/{len(neg)} | {_f(percentile(lat, 0.5))} | {_f(percentile(lat, 0.9))} | "
                f"{sum(bool(r['within_budget']) for r in got)}/{len(got)} | "
                f"{sum(1 for r in got if r['error'])} |"
            )
    return "\n".join(lines)


def rows_from_log(path: Path) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    """Rows printed by a (possibly interrupted) run, one JSON object per line."""
    tasks, classifier = [], []
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        if line.startswith('{"task_row"'):
            tasks.append(json.loads(line)["task_row"])
        elif line.startswith('{"classifier_row"'):
            classifier.append(json.loads(line)["classifier_row"])
    return tasks, classifier


@dataclass
class Results:
    started: str
    models: list[str]
    runs: int
    tasks: list[dict[str, Any]] = field(default_factory=list)
    classifier: list[dict[str, Any]] = field(default_factory=list)


def load_results(path: Path) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    raw = path.read_text(encoding="utf-8")
    if raw.lstrip().startswith("{\n"):
        data = json.loads(raw)
        return list(data["tasks"]), list(data["classifier"])
    return rows_from_log(path)


async def _main(argv: list[str]) -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--models", nargs="+", default=list(DEFAULT_MODELS))
    p.add_argument("--runs", type=int, default=3)
    p.add_argument("--tasks", default="abcdefghij")
    p.add_argument("--base-url", default="http://127.0.0.1:4000")
    p.add_argument("--vault", type=Path, default=DEFAULT_VAULT)
    p.add_argument("--ollama-url", default="http://127.0.0.1:11434")
    p.add_argument("--prices", type=Path, default=DEFAULT_PRICES_FILE, help="price table (PRICES_FILE)")
    p.add_argument("--classifier-only", action="store_true")
    p.add_argument("--skip-classifier", action="store_true")
    p.add_argument("--summarize", type=Path, help="print the tables for a results-*.json or a run log")
    args = p.parse_args(argv)
    if args.summarize:
        print(summarize(*load_results(args.summarize)))
        return 0
    unknown = [t for t in args.tasks if t not in TASKS]
    if unknown:
        p.error(f"unknown task ids: {''.join(unknown)}")
    results = Results(started=time.strftime("%Y%m%d-%H%M%S"), models=list(args.models), runs=args.runs)
    provider = build_provider(args.ollama_url)
    if not args.skip_classifier:
        results.classifier = [asdict(r) for r in await run_classifier(provider, args.models)]
    if not args.classifier_only:
        prices = load_prices(args.prices)
        rows = await run_browser(
            provider, args.models, args.runs, list(args.tasks), args.base_url, args.vault, prices
        )
        results.tasks = [asdict(r) for r in rows]
    print(summarize(results.tasks, results.classifier))
    RESULTS_DIR.mkdir(parents=True, exist_ok=True)
    out = RESULTS_DIR / f"results-{results.started}.json"
    out.write_bytes(json.dumps(asdict(results), indent=1).encode("utf-8"))
    print(f"wrote {out}")
    return 0


if __name__ == "__main__":
    sys.exit(asyncio.run(_main(sys.argv[1:])))
