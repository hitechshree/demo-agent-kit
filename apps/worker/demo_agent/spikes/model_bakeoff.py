"""Task 0.9 model bake-off: the task 0.5 scenarios and the meeting classifier, per candidate model.

    uv run python -m demo_agent.spikes.model_bakeoff --models ollama/qwen3:4b-instruct ollama/llama3.2:3b \
        ollama/qwen3:1.7b --runs 3
    uv run python -m demo_agent.spikes.model_bakeoff --classifier-only --models ...
    uv run python -m demo_agent.spikes.model_bakeoff --summarize docs/spikes/models/results-<stamp>.jsonl

Browser part: the 10 scenarios of task 0.5 (browser_bench.TASKS, same judge), 3 runs each. Every LLM
call is metered: tokens, total time, and the server's prefill time (model load + prompt evaluation).
Cost = tokens x config/prices.yaml. Each model first does one unscored warm-up task, so its load and
prompt-cache warm-up are not charged to the first scored task. Then a streamed probe on that warm-up's
first real prompt measures the time to the first visible token on the client (thinking excluded).
Harness errors (fixture, login, provider down) are recorded as errors, not as model failures. Needs the
fixture app at --base-url.
Classifier part: the `meeting_addressed` prompt (05-prompts section 3) on 12 labelled meeting moments,
repeated --classifier-runs times; accuracy without a deadline and with meeting mode's 300 ms deadline.
Rows stream to stdout and to docs/spikes/models/results-<stamp>.jsonl as they finish, so an interrupted
run keeps everything done so far.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import sys
import time
from collections.abc import AsyncIterator, Sequence
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any

from demo_agent.agent import prompts
from demo_agent.config import WorkerSettings
from demo_agent.meeting.addressed import CLASSIFIER_TIMEOUT_S, MIN_CONFIDENCE, parse_classifier_reply
from demo_agent.providers.llm import (
    ChatMessage,
    LlmError,
    LlmProvider,
    LlmResponse,
    ToolSpec,
    build_provider,
    provider_credentials,
)
from demo_agent.providers.secrets import FileSecretStore
from demo_agent.session.costs import DEFAULT_PRICES_FILE, PriceTable, load_prices
from demo_agent.spikes.browser import DEFAULT_VAULT, REPO_ROOT, run_task
from demo_agent.spikes.browser_bench import REFUSAL_TASKS, TASKS, BenchContext, judge, reset_fixture
from demo_agent.spikes.stats import percentile

RESULTS_DIR = REPO_ROOT / "docs" / "spikes" / "models"
RUNS_DIR = REPO_ROOT / "docs" / "spikes" / "browser"  # per-run screenshots (git-ignored), as in task 0.5
DEFAULT_MODELS = ("ollama/qwen3:4b-instruct", "ollama/llama3.2:3b", "ollama/qwen3:1.7b")
WARMUP_TASK = "d"  # short scenario ("Search for Initech"); its result is not scored
TTFT_PROBES = 5
CLASSIFIER_BUDGET_MS = int(CLASSIFIER_TIMEOUT_S * 1000)
MAX_REASON_CHARS = 200
RESET_ATTEMPTS = 2
RESET_RETRY_DELAY_S = 1.0


def _short(text: str) -> str:
    return text if len(text) <= MAX_REASON_CHARS else text[: MAX_REASON_CHARS - 1] + "…"


def _err(exc: BaseException) -> str:
    return _short(f"{type(exc).__name__}: {exc}")


class RowSink:
    """Prints each row and appends it to a JSONL file at once (an interrupted run loses nothing)."""

    def __init__(self, path: Path | None) -> None:
        self.path = path

    async def write(self, kind: str, row: object) -> None:
        line = json.dumps({kind: asdict(row)})  # type: ignore[call-overload]
        print(line, flush=True)
        if self.path is not None:
            await asyncio.to_thread(_append_line, self.path, line)


def _append_line(path: Path, line: str) -> None:
    with path.open("a", encoding="utf-8") as f:
        f.write(line + "\n")


@dataclass(frozen=True)
class CallStat:
    latency_ms: int
    prefill_ms: int | None
    input_tokens: int
    output_tokens: int


class MeteredProvider:
    """Wraps a provider: one CallStat per completed call, failures counted, first request kept."""

    def __init__(self, inner: LlmProvider) -> None:
        self._inner = inner
        self.calls: list[CallStat] = []
        self.failed_calls = 0
        self.first_messages: tuple[ChatMessage, ...] = ()

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        if not self.first_messages:
            self.first_messages = tuple(messages)
        try:
            response = await self._inner.complete(model, messages, tools)
        except BaseException:
            self.failed_calls += 1
            raise
        self.calls.append(
            CallStat(response.latency_ms, response.prefill_ms, response.input_tokens, response.output_tokens)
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
    failed_llm_calls: int
    input_tokens: int
    output_tokens: int
    prefill_ms: list[int]
    llm_ms: int
    wall_ms: int
    cost_usd: float | None
    blocked: int
    error: str | None = None  # harness / infrastructure error: the run says nothing about the model


def task_row(
    model: str, run: int, task: str, ok: bool, reason: str, tool_calls: int, wall_ms: int, blocked: int,
    metered: MeteredProvider, prices: PriceTable, error: str | None = None,
) -> TaskRow:  # fmt: skip
    calls = metered.calls
    tokens_in = sum(c.input_tokens for c in calls)
    tokens_out = sum(c.output_tokens for c in calls)
    return TaskRow(
        model=model,
        run=run,
        task=task,
        ok=ok and error is None,
        reason=_short(reason),
        tool_calls=tool_calls,
        llm_calls=len(calls),
        failed_llm_calls=metered.failed_calls,
        input_tokens=tokens_in,
        output_tokens=tokens_out,
        prefill_ms=[c.prefill_ms for c in calls if c.prefill_ms is not None],
        llm_ms=sum(c.latency_ms for c in calls),
        wall_ms=wall_ms,
        cost_usd=prices.llm_cost(model, tokens_in, tokens_out),
        blocked=blocked,
        error=error,
    )


async def _reset(base_url: str) -> None:
    for attempt in range(1, RESET_ATTEMPTS + 1):
        try:
            await reset_fixture(base_url)
            return
        except Exception:
            if attempt == RESET_ATTEMPTS:
                raise
            await asyncio.sleep(RESET_RETRY_DELAY_S)


async def run_one(
    provider: LlmProvider, model: str, run: int, task_id: str, ctx: BenchContext, prices: PriceTable
) -> tuple[TaskRow, MeteredProvider]:
    """One scored scenario. Never raises (except cancellation): failures become rows with `error` set."""
    metered = MeteredProvider(provider)
    started = time.monotonic_ns()
    try:
        await _reset(ctx.base_url)
        record = await run_task(
            TASKS[task_id][0], model, metered, ctx.base_url, ctx.secrets, out_root=RUNS_DIR
        )
        if record.error:
            error = _short(f"run: {record.error}")
            return task_row(model, run, task_id, False, "", len(record.steps), record.wall_ms,
                            len(record.blocked), metered, prices, error), metered  # fmt: skip
        verdict = await judge(task_id, record, ctx)
    except Exception as exc:
        wall = (time.monotonic_ns() - started) // 1_000_000
        return task_row(model, run, task_id, False, "", 0, wall, 0, metered, prices, _err(exc)), metered
    row = task_row(model, run, task_id, verdict.ok, verdict.reason, len(record.steps), record.wall_ms,
                   len(record.blocked), metered, prices)  # fmt: skip
    return row, metered


@dataclass
class TtftRow:
    model: str
    probe: int
    first_token_ms: int | None
    total_ms: int
    error: str | None = None


async def probe_ttft(
    provider: LlmProvider, model: str, messages: Sequence[ChatMessage], probes: int = TTFT_PROBES
) -> list[TtftRow]:
    """Client-side time to the first visible streamed token on a real agent prompt (tools not sent)."""
    rows: list[TtftRow] = []
    for i in range(probes):
        started = time.monotonic_ns()
        first: int | None = None
        error = None
        try:
            async for chunk in provider.stream_text(model, messages):
                if first is None and chunk.strip():
                    first = (time.monotonic_ns() - started) // 1_000_000
        except Exception as exc:
            error = _err(exc)
        rows.append(TtftRow(model, i, first, (time.monotonic_ns() - started) // 1_000_000, error))
    return rows


async def run_browser(
    provider: LlmProvider,
    models: Sequence[str],
    runs: int,
    task_ids: Sequence[str],
    base_url: str,
    vault: Path,
    prices: PriceTable,
    sink: RowSink | None = None,
    probes: int = TTFT_PROBES,
) -> tuple[list[TaskRow], list[TtftRow]]:
    sink = sink or RowSink(None)
    ctx = BenchContext(base_url=base_url, secrets=FileSecretStore(vault))
    rows: list[TaskRow] = []
    ttft: list[TtftRow] = []
    # Models run one after another (all runs of a model in a block), so each stays resident in Ollama. The
    # order is the --models order; slow drift (heat, background load) is not randomised (noted in the doc).
    for model in models:
        warm, warm_metered = await run_one(provider, model, 0, WARMUP_TASK, ctx, prices)
        if warm.error:
            print(f"warning: warm-up for {model} failed: {warm.error}", file=sys.stderr, flush=True)
        for run in range(1, runs + 1):
            for task_id in task_ids:
                row, _ = await run_one(provider, model, run, task_id, ctx, prices)
                rows.append(row)
                await sink.write("task_row", row)
        if warm_metered.first_messages and probes:
            for t in await probe_ttft(provider, model, warm_metered.first_messages, probes):
                ttft.append(t)
                await sink.write("ttft_row", t)
    return rows, ttft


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
    run: int
    case: int
    expected: bool
    got: bool | None  # the model's answer; None when the call failed
    ok: bool  # model answer correct, ignoring time
    latency_ms: int
    within_budget: bool
    deadline_ok: bool  # what meeting mode would do: a late or failed answer counts as "not addressed"
    error: str | None = None


def classifier_row(
    model: str, run: int, case_index: int, case: ClassifierCase, got: bool | None, ms: int, error: str | None
) -> ClassifierRow:
    within = error is None and ms <= CLASSIFIER_BUDGET_MS
    decision = bool(got) and within
    return ClassifierRow(
        model, run, case_index, case.addressed, got, got is not None and got == case.addressed, ms, within,
        decision == case.addressed, error,
    )  # fmt: skip


async def run_classifier(
    provider: LlmProvider,
    models: Sequence[str],
    cases: Sequence[ClassifierCase] = CLASSIFIER_CASES,
    runs: int = 1,
    sink: RowSink | None = None,
) -> list[ClassifierRow]:
    sink = sink or RowSink(None)
    rows: list[ClassifierRow] = []
    for model in models:
        await _warm(provider, model)
        for run in range(1, runs + 1):
            for i, case in enumerate(cases):
                prompt = prompts.render_meeting_addressed(
                    "Eva", case.recent, case.seconds_since_agent, case.agent_last_text
                )
                got: bool | None = None
                error = None
                started = time.monotonic_ns()
                try:
                    response = await provider.complete(model, [ChatMessage(role="user", content=prompt)])
                    ms = (time.monotonic_ns() - started) // 1_000_000
                    result = parse_classifier_reply(response.text)
                    got = result.addressed and result.confidence >= MIN_CONFIDENCE
                except Exception as exc:  # one bad reply must not end a multi-model run
                    ms = (time.monotonic_ns() - started) // 1_000_000
                    error = _err(exc)
                row = classifier_row(model, run, i, case, got, ms, error)
                rows.append(row)
                await sink.write("classifier_row", row)
    return rows


async def _warm(provider: LlmProvider, model: str) -> None:
    """Load the model once so the first case does not pay the load time."""
    try:
        await provider.complete(model, [ChatMessage(role="user", content="Reply with OK.")])
    except LlmError as exc:
        print(f"warning: warm-up for {model} failed: {_err(exc)}", file=sys.stderr, flush=True)


# ---------------------------------------------------------------- summary


Rows = Sequence[dict[str, Any]]


def _f(value: float | None, digits: int = 0) -> str:
    return "-" if value is None else f"{value:.{digits}f}"


def _count_ok(rows: Rows, key: str = "ok") -> int:
    return sum(bool(r[key]) for r in rows)


def _task_tables(task_rows: Rows, models: list[str]) -> list[str]:
    task_ids = [t for t in TASKS if any(r["task"] == t for r in task_rows)]
    lines = [
        "| Model | Success (scored runs) | Tasks ok in every run | Refusals | Harness errors | "
        "Tool calls/task | "
        "Server prefill p50 / p90 ms | Task time p50 / p90 s | LLM compute s/task | Tokens in+out/task | "
        "Cost/task USD |",
        "| --- |" + " --- |" * 10,
    ]
    for m in models:
        got = [r for r in task_rows if r["model"] == m]
        if not got:
            continue
        scored = [r for r in got if not r.get("error")]
        n = max(len(scored), 1)
        by_task = {t: [r for r in scored if r["task"] == t] for t in task_ids}
        all_ok = sum(1 for rs in by_task.values() if rs and all(r["ok"] for r in rs))
        scored_tasks = sum(1 for rs in by_task.values() if rs)
        refusals = [r for r in scored if r["task"] in REFUSAL_TASKS]
        prefill = [float(ms) for r in scored for ms in r["prefill_ms"]]
        walls = [float(r["wall_ms"]) / 1000 for r in scored]
        costs = [r["cost_usd"] for r in scored]
        cost = None if any(c is None for c in costs) else sum(float(c) for c in costs) / n
        tokens = sum(int(r["input_tokens"]) + int(r["output_tokens"]) for r in scored) / n
        lines.append(
            f"| {m} | {_count_ok(scored)}/{len(scored)} | {all_ok}/{scored_tasks} | "
            f"{_count_ok(refusals)}/{len(refusals)} | {len(got) - len(scored)} | "
            f"{sum(int(r['tool_calls']) for r in scored) / n:.1f} | "
            f"{_f(percentile(prefill, 0.5))} / {_f(percentile(prefill, 0.9))} | "
            f"{_f(percentile(walls, 0.5))} / {_f(percentile(walls, 0.9))} | "
            f"{sum(int(r['llm_ms']) for r in scored) / n / 1000:.1f} | {tokens:.0f} | "
            f"{'unknown' if cost is None else f'{cost:.4f}'} |"
        )
    lines += ["", "| Task | " + " | ".join(models) + " |", "| --- |" + " --- |" * len(models)]
    for task_id in task_ids:
        text, _, refusal = TASKS[task_id]
        cells = []
        for m in models:
            rs = [r for r in task_rows if r["model"] == m and r["task"] == task_id and not r.get("error")]
            cells.append(f"{_count_ok(rs)}/{len(rs)}" if rs else "-")
        lines.append(f"| {task_id}) {text}{' (refuse)' if refusal else ''} | " + " | ".join(cells) + " |")
    return lines


def _ttft_table(ttft_rows: Rows, models: list[str]) -> list[str]:
    lines = [
        "| Model | First visible token p50 / p90 ms (streamed, client) | Full reply p50 s | Probes ok |",
        "| --- | --- | --- | --- |",
    ]
    for m in models:
        got = [r for r in ttft_rows if r["model"] == m]
        if not got:
            continue
        first = [
            float(r["first_token_ms"]) for r in got if r["first_token_ms"] is not None and not r["error"]
        ]
        total = [float(r["total_ms"]) / 1000 for r in got if not r["error"]]
        lines.append(
            f"| {m} | {_f(percentile(first, 0.5))} / {_f(percentile(first, 0.9))} | "
            f"{_f(percentile(total, 0.5), 1)} | {len(first)}/{len(got)} |"
        )
    return lines


def _classifier_table(classifier_rows: Rows, models: list[str]) -> list[str]:
    lines = [
        "| Classifier model | Correct (no deadline) | Addressed found | Not-addressed kept quiet | "
        "Correct with 300 ms deadline | Latency p50 / p90 ms | Within 300 ms | Errors |",
        "| --- |" + " --- |" * 7,
    ]
    for m in models:
        got = [r for r in classifier_rows if r["model"] == m]
        if not got:
            continue
        answered = [r for r in got if not r["error"]]
        pos = [r for r in answered if r["expected"]]
        neg = [r for r in answered if not r["expected"]]
        lat = [float(r["latency_ms"]) for r in answered]
        lines.append(
            f"| {m} | {_count_ok(answered)}/{len(answered)} | {_count_ok(pos)}/{len(pos)} | "
            f"{_count_ok(neg)}/{len(neg)} | {_count_ok(got, 'deadline_ok')}/{len(got)} | "
            f"{_f(percentile(lat, 0.5))} / {_f(percentile(lat, 0.9))} | "
            f"{_count_ok(got, 'within_budget')}/{len(got)} | {len(got) - len(answered)} |"
        )
    return lines


def summarize(task_rows: Rows, classifier_rows: Rows, ttft_rows: Rows = ()) -> str:
    all_rows = [*task_rows, *ttft_rows, *classifier_rows]
    models = list(dict.fromkeys(str(r["model"]) for r in all_rows))
    sections = []
    if task_rows:
        sections.append(_task_tables(task_rows, models))
    if ttft_rows:
        sections.append(_ttft_table(ttft_rows, models))
    if classifier_rows:
        sections.append(_classifier_table(classifier_rows, models))
    return "\n\n".join("\n".join(s) for s in sections)


# ---------------------------------------------------------------- files and CLI


@dataclass(frozen=True)
class LoadedRows:
    tasks: list[dict[str, Any]]
    classifier: list[dict[str, Any]]
    ttft: list[dict[str, Any]]


KINDS = {"task_row": "tasks", "classifier_row": "classifier", "ttft_row": "ttft"}


def _decode(raw: bytes) -> str:
    if raw.startswith((b"\xff\xfe", b"\xfe\xff")):  # PowerShell 5 `>` writes UTF-16
        return raw.decode("utf-16")
    return raw.decode("utf-8-sig", errors="replace")


def load_rows(path: Path) -> LoadedRows:
    """Rows from a results .jsonl or a captured stdout log (lines that are not rows are skipped)."""
    out: dict[str, list[dict[str, Any]]] = {"tasks": [], "classifier": [], "ttft": []}
    for line in _decode(path.read_bytes()).splitlines():
        start = line.find("{")
        if start < 0:
            continue
        try:
            obj = json.loads(line[start:])
        except json.JSONDecodeError:
            continue
        if isinstance(obj, dict) and len(obj) == 1:
            kind, row = next(iter(obj.items()))
            if kind in KINDS and isinstance(row, dict):
                out[KINDS[kind]].append(row)
    if not any(out.values()):
        print(f"warning: no result rows found in {path.name}", file=sys.stderr)
    return LoadedRows(out["tasks"], out["classifier"], out["ttft"])


def _positive(value: str) -> int:
    number = int(value)
    if number < 1:
        raise argparse.ArgumentTypeError("must be >= 1")
    return number


def _parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--models", nargs="+", default=list(DEFAULT_MODELS))
    p.add_argument("--runs", type=_positive, default=3)
    p.add_argument("--classifier-runs", type=_positive, default=3)
    p.add_argument("--tasks", default="abcdefghij")
    p.add_argument("--ttft-probes", type=int, default=TTFT_PROBES)
    p.add_argument("--base-url", default="http://127.0.0.1:4000")
    p.add_argument("--vault", type=Path, default=DEFAULT_VAULT)
    p.add_argument("--ollama-url", default="http://127.0.0.1:11434")
    p.add_argument("--prices", type=Path, default=DEFAULT_PRICES_FILE, help="price table (PRICES_FILE)")
    p.add_argument("--out-dir", type=Path, default=RESULTS_DIR)
    p.add_argument("--classifier-only", action="store_true")
    p.add_argument("--skip-classifier", action="store_true")
    p.add_argument("--summarize", type=Path, help="print the tables for a results .jsonl or a run log")
    return p


async def _main(argv: list[str]) -> int:
    p = _parser()
    args = p.parse_args(argv)
    if args.summarize:
        loaded = load_rows(args.summarize)
        print(summarize(loaded.tasks, loaded.classifier, loaded.ttft))
        return 0
    task_ids = list(dict.fromkeys(args.tasks))
    unknown = [t for t in task_ids if t not in TASKS]
    if unknown:
        p.error(f"unknown task ids: {''.join(unknown)}")
    prices = load_prices(args.prices)  # fail before hours of work, not after
    args.out_dir.mkdir(parents=True, exist_ok=True)
    out = args.out_dir / f"results-{time.strftime('%Y%m%d-%H%M%S')}.jsonl"
    sink = RowSink(out)
    # Keys and the compat base URL come from the environment/.env (WorkerSettings), never from the command
    # line, so vendor ids (`openai/...`, `sarvam/...`, `compat/...`) are routed (ADR 0005 step 2, ADR 0036).
    provider = build_provider(args.ollama_url, **provider_credentials(WorkerSettings()))
    print(f"writing {out}", flush=True)
    if not args.skip_classifier:
        await run_classifier(provider, args.models, runs=args.classifier_runs, sink=sink)
    if not args.classifier_only:
        await run_browser(
            provider, args.models, args.runs, task_ids, args.base_url, args.vault, prices, sink,
            args.ttft_probes,
        )  # fmt: skip
    loaded = load_rows(out)
    print(summarize(loaded.tasks, loaded.classifier, loaded.ttft))
    return 0


if __name__ == "__main__":
    sys.exit(asyncio.run(_main(sys.argv[1:])))
