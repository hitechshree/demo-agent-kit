from __future__ import annotations

import json
from collections.abc import AsyncIterator, Sequence
from pathlib import Path
from typing import Any

import pytest

from demo_agent.providers.llm import ChatMessage, FakeLlmProvider, LlmError, LlmResponse, ToolSpec
from demo_agent.session.costs import PriceTable, TokenPrice, load_prices
from demo_agent.spikes import model_bakeoff as mb
from demo_agent.spikes.browser import RunRecord
from demo_agent.spikes.browser_bench import TASKS, Verdict

PRICES = PriceTable(version=1, llm={"paid/m": TokenPrice(2.0, 8.0), "ollama/free": TokenPrice(0.0, 0.0)})


def resp(text: str = "", **kw: Any) -> LlmResponse:
    return LlmResponse(text, (), "m", **kw)


# ---------------------------------------------------------------- prices


def test_llm_cost_per_million_tokens() -> None:
    assert PRICES.llm_cost("paid/m", 1_000_000, 500_000) == pytest.approx(6.0)
    assert PRICES.llm_cost("ollama/free", 10, 10) == 0.0
    assert PRICES.llm_cost("unknown/x", 10, 10) is None  # unknown is not free


def test_repo_price_file_loads_and_covers_bakeoff_models() -> None:
    table = load_prices()
    assert all(m in table.llm for m in mb.DEFAULT_MODELS)


@pytest.mark.parametrize(
    "body",
    [
        "[]",
        "version: 1\n",
        "llm:\n  a/b: 3\n",
        "llm:\n  a/b: {input_per_mtok: x, output_per_mtok: 1}\n",
        "llm:\n  a/b: {input_per_mtok: 1}\n",
        "llm:\n  a/b: {input_per_mtok: -1, output_per_mtok: 1}\n",
        "llm:\n  a/b: {input_per_mtok: .nan, output_per_mtok: 1}\n",
        "llm:\n  a/b: {input_per_mtok: true, output_per_mtok: 1}\n",
    ],
)
def test_bad_price_files_are_rejected(tmp_path: Path, body: str) -> None:
    f = tmp_path / "prices.yaml"
    f.write_text(body, encoding="utf-8")
    with pytest.raises(ValueError, match=r"prices\.yaml"):
        load_prices(f)


# ---------------------------------------------------------------- metering and rows


class Flaky(FakeLlmProvider):
    """FakeLlmProvider whose reply text 'RAISE' raises instead; streams fixed chunks."""

    chunks: tuple[str, ...] = ("", "  ", "Hello", " there")

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        reply = await super().complete(model, messages, tools)
        if reply.text == "RAISE":
            raise LlmError("down")
        if reply.text == "OVERFLOW":
            return resp('{"addressed": true, "confidence": ' + "9" * 500 + "}")
        return reply

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        if self.chunks == ("RAISE",):
            raise LlmError("stream down")
        for c in self.chunks:
            yield c


async def test_metered_provider_records_calls_failures_and_first_request() -> None:
    fake = Flaky([resp("a", input_tokens=10, output_tokens=2, latency_ms=50, prefill_ms=30), resp("RAISE")])
    metered = mb.MeteredProvider(fake)
    first = [ChatMessage(role="user", content="q1")]
    await metered.complete("m", first)
    with pytest.raises(LlmError):
        await metered.complete("m", [ChatMessage(role="user", content="q2")])
    assert metered.calls == [mb.CallStat(50, 30, 10, 2)]
    assert metered.failed_calls == 1 and metered.first_messages == tuple(first)
    assert [t async for t in metered.stream_text("m", [])] == list(Flaky.chunks)


def test_task_row_sums_calls_and_prices_them() -> None:
    metered = mb.MeteredProvider(FakeLlmProvider([]))
    metered.calls = [mb.CallStat(100, 40, 1_000, 100), mb.CallStat(200, None, 2_000, 50)]
    row = mb.task_row("paid/m", 1, "a", True, "ok", 3, 5_000, 0, metered, PRICES)
    assert (row.llm_calls, row.input_tokens, row.output_tokens, row.llm_ms) == (2, 3_000, 150, 300)
    assert row.prefill_ms == [40] and row.error is None and row.ok
    assert row.cost_usd == pytest.approx((3_000 * 2 + 150 * 8) / 1_000_000)
    assert mb.task_row("unknown/x", 1, "a", True, "ok", 0, 0, 0, metered, PRICES).cost_usd is None
    errored = mb.task_row("paid/m", 1, "a", True, "x" * 500, 0, 0, 0, metered, PRICES, error="boom")
    assert not errored.ok and len(errored.reason) == mb.MAX_REASON_CHARS


# ---------------------------------------------------------------- browser runs


@pytest.fixture
def stubbed(monkeypatch: pytest.MonkeyPatch) -> dict[str, Any]:
    """run_task / judge / reset_fixture replaced; behaviour per task id set through the returned dict."""
    state: dict[str, Any] = {
        "resets": 0, "failing_resets": set(), "run_error": set(), "raise_in": set(), "ok": {"a"},
    }  # fmt: skip

    async def fake_reset(base_url: str) -> None:
        state["resets"] += 1
        if state["resets"] in state["failing_resets"]:  # 1-based number of this reset call
            raise OSError("fixture down")

    async def fake_run_task(task, model, llm, base_url, secrets, out_root):  # type: ignore[no-untyped-def]
        await llm.complete(model, [ChatMessage(role="system", content=f"sys {task}")])
        task_id = next(t for t, v in TASKS.items() if v[0] == task)
        if task_id in state["raise_in"]:
            raise RuntimeError("playwright crashed")
        error = "login failed" if task_id in state["run_error"] else None
        return RunRecord(run_id="r", task=task, model=model, strong_model=model, wall_ms=1234, error=error)

    async def fake_judge(task_id, record, ctx):  # type: ignore[no-untyped-def]
        return Verdict(task_id in state["ok"], "checked")

    monkeypatch.setattr(mb, "reset_fixture", fake_reset)
    monkeypatch.setattr(mb, "run_task", fake_run_task)
    monkeypatch.setattr(mb, "judge", fake_judge)
    monkeypatch.setattr(mb, "RESET_RETRY_DELAY_S", 0)
    return state


async def test_run_browser_warms_up_scores_and_probes(stubbed: dict[str, Any], tmp_path: Path) -> None:
    fake = Flaky([resp(input_tokens=7, output_tokens=3, prefill_ms=9)] * 10)
    sink = mb.RowSink(tmp_path / "r.jsonl")
    rows, ttft = await mb.run_browser(
        fake, ["paid/m"], 2, ["a", "f"], "http://fixture", tmp_path / "v.json", PRICES, sink, probes=2
    )
    assert [(r.run, r.task, r.ok) for r in rows] == [
        (1, "a", True),
        (1, "f", False),
        (2, "a", True),
        (2, "f", False),
    ]
    assert stubbed["resets"] == 5  # warm-up + 4 scored
    assert rows[0].prefill_ms == [9] and rows[0].wall_ms == 1234
    # the probe streams the warm-up task's first prompt; blank chunks do not count as the first token
    assert len(ttft) == 2 and all(t.first_token_ms is not None and t.error is None for t in ttft)
    assert fake.requests[0][1][0].content == f"sys {TASKS[mb.WARMUP_TASK][0]}"
    loaded = mb.load_rows(tmp_path / "r.jsonl")
    assert (len(loaded.tasks), len(loaded.ttft), len(loaded.classifier)) == (4, 2, 0)


async def test_harness_failures_become_error_rows_not_model_failures(
    stubbed: dict[str, Any], tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    stubbed["raise_in"] = {"b"}
    stubbed["run_error"] = {"c"}
    stubbed["failing_resets"] = {1, 3, 4}  # warm-up recovers on its retry; task "a" fails both attempts
    rows, _ = await mb.run_browser(
        Flaky([]), ["paid/m"], 1, ["a", "b", "c", "e"], "http://fx", tmp_path / "v", PRICES, probes=0
    )
    by_task = {r.task: r for r in rows}
    assert by_task["a"].error == "OSError: fixture down"
    assert by_task["b"].error == "RuntimeError: playwright crashed"
    assert by_task["c"].error == "run: login failed"
    assert by_task["e"].error is None and not by_task["e"].ok  # a real model failure
    assert not any(r.ok for r in rows if r.error)
    table = mb.summarize([json.loads(json.dumps(r.__dict__)) for r in rows], [])
    assert "| paid/m | 0/1 | 0/1 | 0/0 | 3 |" in table  # errors excluded from success, counted apart
    assert "warning" not in capsys.readouterr().err  # warm-up reset recovered on retry


async def test_failed_warmup_warns_and_continues(
    stubbed: dict[str, Any], tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    stubbed["raise_in"] = {mb.WARMUP_TASK}
    rows, ttft = await mb.run_browser(Flaky([]), ["m1"], 1, ["a"], "http://fx", tmp_path / "v", PRICES)
    assert len(rows) == 1 and rows[0].ok
    assert "warm-up for m1 failed" in capsys.readouterr().err
    assert len(ttft) == mb.TTFT_PROBES  # the warm-up still captured its first prompt


async def test_ttft_probe_records_stream_errors() -> None:
    fake = Flaky([])
    fake.chunks = ("RAISE",)
    rows = await mb.probe_ttft(fake, "m", [ChatMessage(role="user", content="x")], probes=1)
    assert rows[0].first_token_ms is None and rows[0].error == "LlmError: stream down"


# ---------------------------------------------------------------- classifier


CASES = (
    mb.ClassifierCase((("Tom", "How does it work?"),), 4, "shown", True),
    mb.ClassifierCase((("Tom", "Aisha, lunch?"),), 4, "shown", False),
    mb.ClassifierCase((("Tom", "And reminders?"),), 4, "shown", True),
    mb.ClassifierCase((("Tom", "And exports?"),), 4, "shown", True),
    mb.ClassifierCase((("Tom", "Aisha, coffee?"),), 4, "shown", False),
    mb.ClassifierCase((("Tom", "And invoices?"),), 4, "shown", True),
)


async def test_run_classifier_scores_replies_and_survives_errors(capsys: pytest.CaptureFixture[str]) -> None:
    fake = Flaky(
        [
            resp("RAISE"),  # warm-up fails: warned, run continues
            resp('{"addressed": true, "confidence": 0.9}'),
            resp('{"addressed": false, "confidence": 0.9}'),
            resp('{"addressed": true, "confidence": 0.69}'),  # below MIN_CONFIDENCE: not addressed
            resp('{"addressed": true, "confidence": 0.7}'),  # exactly the threshold: addressed
            resp("RAISE"),  # failed call on a negative case
            resp("OVERFLOW"),  # a 500-digit number must not end the run
        ]
    )
    rows = await mb.run_classifier(fake, ["ollama/x"], CASES)
    assert [r.ok for r in rows] == [True, True, False, True, False, False]
    assert [r.got for r in rows] == [True, False, False, True, None, None]
    assert rows[4].error == "LlmError: down" and rows[5].error is not None and "Overflow" in rows[5].error
    # with the deadline a failed call means "not addressed": right for a negative case, wrong for a positive
    assert [r.deadline_ok for r in rows][4:] == [True, False]
    assert "warm-up for ollama/x failed" in capsys.readouterr().err
    prompt = fake.requests[1][1][0].content
    assert "Eva" in prompt and "How does it work?" in prompt


def test_classifier_row_applies_the_300_ms_deadline() -> None:
    case_pos, case_neg = CASES[0], CASES[1]
    on_time = mb.classifier_row("m", 1, 0, case_pos, True, mb.CLASSIFIER_BUDGET_MS, None)
    late = mb.classifier_row("m", 1, 0, case_pos, True, mb.CLASSIFIER_BUDGET_MS + 1, None)
    late_neg = mb.classifier_row("m", 1, 1, case_neg, False, 5_000, None)
    assert (on_time.ok, on_time.within_budget, on_time.deadline_ok) == (True, True, True)
    assert (late.ok, late.within_budget, late.deadline_ok) == (True, False, False)
    assert (late_neg.ok, late_neg.deadline_ok) == (True, True)


async def test_classifier_runs_repeat_cases() -> None:
    reply = '{"addressed": true, "confidence": 0.9}'
    rows = await mb.run_classifier(Flaky([resp("OK")] + [resp(reply)] * 4), ["m"], CASES[:2], runs=2)
    assert [(r.run, r.case) for r in rows] == [(1, 0), (1, 1), (2, 0), (2, 1)]


def test_classifier_cases_are_balanced() -> None:
    labels = [c.addressed for c in mb.CLASSIFIER_CASES]
    assert labels.count(True) == labels.count(False) == 6


# ---------------------------------------------------------------- summary and files


def _task(
    model: str, task: str, ok: bool, cost: float | None = 0.0, error: str | None = None
) -> dict[str, Any]:
    return {
        "model": model, "run": 1, "task": task, "ok": ok, "reason": "", "tool_calls": 2, "llm_calls": 3,
        "failed_llm_calls": 0, "input_tokens": 100, "output_tokens": 10, "prefill_ms": [100, 300],
        "llm_ms": 900, "wall_ms": 4_000, "cost_usd": cost, "blocked": 0, "error": error,
    }  # fmt: skip


def _cls(model: str, expected: bool, ok: bool, ms: int, error: str | None = None) -> dict[str, Any]:
    within = error is None and ms <= 300
    return {
        "model": model, "run": 1, "case": 0, "expected": expected, "got": None if error else expected == ok,
        "ok": ok, "latency_ms": ms, "within_budget": within, "deadline_ok": ok and within, "error": error,
    }  # fmt: skip


def test_summarize_tables() -> None:
    tasks = [
        _task("m1", "a", True),
        _task("m1", "f", True),
        _task("m1", "a", False, error="OSError: x"),
        _task("m2", "a", False, None),
    ]
    ttft = [
        {"model": "m1", "probe": 0, "first_token_ms": 400, "total_ms": 2_000, "error": None},
        {"model": "m1", "probe": 1, "first_token_ms": None, "total_ms": 5, "error": "LlmError: x"},
    ]
    classifier = [_cls("m1", True, True, 200), _cls("m1", False, False, 900), _cls("m1", True, False, 2, "E")]
    out = mb.summarize(tasks, classifier, ttft)
    assert "| m1 | 2/2 | 2/2 | 1/1 | 1 | 2.0 | 200 / 300 | 4 / 4 | 0.9 | 110 | 0.0000 |" in out
    assert "| m2 | 0/1 | 0/1 | 0/0 | 0 |" in out and "unknown |" in out
    assert "| a) Show me customer Acme's invoices | 1/1 | 0/1 |" in out
    assert "| m1 | 400 / 400 | 2.0 | 1/2 |" in out
    assert "| m1 | 1/2 | 1/1 | 0/1 | 1/3 | 550 / 830 | 1/3 | 1 |" in out
    assert mb.summarize([], []) == ""


def test_load_rows_tolerates_logs_bom_and_utf16(tmp_path: Path, capsys: pytest.CaptureFixture[str]) -> None:
    lines = [
        "noise",
        "2026-12-15 18:00:00 " + json.dumps({"task_row": _task("m1", "a", True)}),
        '{"task_row": {broken',
        json.dumps({"classifier_row": _cls("m1", True, True, 100)}),
        json.dumps({"other": 1, "x": 2}),
    ]
    text = "\n".join(lines) + "\n"
    for name, raw in (("a.log", text.encode("utf-8-sig")), ("b.log", text.encode("utf-16"))):
        (tmp_path / name).write_bytes(raw)
        loaded = mb.load_rows(tmp_path / name)
        assert (len(loaded.tasks), len(loaded.classifier), len(loaded.ttft)) == (1, 1, 0)
    (tmp_path / "empty.log").write_text("nothing\n", encoding="utf-8")
    assert mb.load_rows(tmp_path / "empty.log").tasks == []
    assert "no result rows found in empty.log" in capsys.readouterr().err


async def test_cli_summarize_validation_and_classifier_only(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    log = tmp_path / "run.log"
    log.write_text(json.dumps({"task_row": _task("m1", "a", True)}) + "\n", encoding="utf-8")
    assert await mb._main(["--summarize", str(log)]) == 0
    assert "| m1 | 1/1 |" in capsys.readouterr().out
    for bad in (["--tasks", "az"], ["--runs", "0"]):
        with pytest.raises(SystemExit):
            await mb._main(bad)
    bad_prices = tmp_path / "p.yaml"
    bad_prices.write_text("[]", encoding="utf-8")
    with pytest.raises(ValueError, match=r"p\.yaml"):
        await mb._main(["--prices", str(bad_prices)])  # fails before any model is called

    reply = '{"addressed": true, "confidence": 0.9}'
    monkeypatch.setattr(mb, "build_provider", lambda _url, **_kw: Flaky([resp("OK")] + [resp(reply)] * 12))
    assert (
        await mb._main(
            ["--classifier-only", "--classifier-runs", "1", "--models", "m", "--out-dir", str(tmp_path)]
        )
        == 0
    )
    out = capsys.readouterr().out
    assert "| m | 6/12 | 6/6 | 0/6 |" in out
    written = next(tmp_path.glob("results-*.jsonl"))  # noqa: ASYNC240
    assert len(mb.load_rows(written).classifier) == 12


async def test_cli_runs_browser_part_with_skip_classifier(
    stubbed: dict[str, Any],
    tmp_path: Path,
    monkeypatch: pytest.MonkeyPatch,
    capsys: pytest.CaptureFixture[str],
) -> None:
    monkeypatch.setattr(mb, "build_provider", lambda _url, **_kw: Flaky([]))
    argv = ["--skip-classifier", "--models", "m", "--runs", "1", "--tasks", "aa", "--ttft-probes", "1"]
    assert await mb._main([*argv, "--out-dir", str(tmp_path)]) == 0
    loaded = mb.load_rows(next(tmp_path.glob("results-*.jsonl")))  # noqa: ASYNC240
    assert [r["task"] for r in loaded.tasks] == ["a"] and len(loaded.ttft) == 1 and loaded.classifier == []
