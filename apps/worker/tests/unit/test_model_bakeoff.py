from __future__ import annotations

import json
from pathlib import Path

import pytest

from demo_agent.providers.llm import FakeLlmProvider, LlmError, LlmResponse
from demo_agent.session.costs import PriceTable, TokenPrice, load_prices
from demo_agent.spikes import model_bakeoff as mb

PRICES = PriceTable(version=1, llm={"paid/m": TokenPrice(2.0, 8.0), "ollama/free": TokenPrice(0.0, 0.0)})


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
    ],
)
def test_bad_price_files_are_rejected(tmp_path: Path, body: str) -> None:
    f = tmp_path / "prices.yaml"
    f.write_text(body, encoding="utf-8")
    with pytest.raises(ValueError, match=r"prices\.yaml"):
        load_prices(f)


# ---------------------------------------------------------------- metering and rows


async def test_metered_provider_records_each_call() -> None:
    fake = FakeLlmProvider(
        [
            LlmResponse("a", (), "m", input_tokens=10, output_tokens=2, latency_ms=50, first_token_ms=30),
            LlmResponse("b", (), "m", input_tokens=5, output_tokens=1, latency_ms=20),
        ]
    )
    metered = mb.MeteredProvider(fake)
    await metered.complete("m", [])
    await metered.complete("m", [])
    assert metered.calls == [mb.CallStat(50, 30, 10, 2), mb.CallStat(20, None, 5, 1)]
    assert [t async for t in metered.stream_text("m", [])] == []  # passes through to the inner provider


def test_task_row_sums_calls_and_prices_them() -> None:
    calls = [mb.CallStat(100, 40, 1_000, 100), mb.CallStat(200, None, 2_000, 50)]
    row = mb.task_row("paid/m", 1, "a", True, "ok", 3, 5_000, 0, calls, PRICES)
    assert (row.llm_calls, row.input_tokens, row.output_tokens, row.llm_ms) == (2, 3_000, 150, 300)
    assert row.first_token_ms == [40]
    assert row.cost_usd == pytest.approx((3_000 * 2 + 150 * 8) / 1_000_000)
    assert mb.task_row("unknown/x", 1, "a", True, "ok", 0, 0, 0, calls, PRICES).cost_usd is None


# ---------------------------------------------------------------- classifier


async def test_run_classifier_scores_replies_and_survives_errors() -> None:
    cases = (
        mb.ClassifierCase((("Tom", "How does it work?"),), 4, "shown", True),
        mb.ClassifierCase((("Tom", "Aisha, lunch?"),), 4, "shown", False),
        mb.ClassifierCase((("Tom", "And reminders?"),), 4, "shown", True),
        mb.ClassifierCase((("Tom", "And exports?"),), 4, "shown", True),
    )

    class Scripted(FakeLlmProvider):
        async def complete(self, model, messages, tools=()):  # type: ignore[no-untyped-def]
            reply = await super().complete(model, messages, tools)
            if reply.text == "RAISE":
                raise LlmError("down")
            return reply

    fake = Scripted(
        [
            LlmResponse("OK", (), "m"),  # warm-up
            LlmResponse('{"addressed": true, "confidence": 0.9}', (), "m"),
            LlmResponse('{"addressed": false, "confidence": 0.9}', (), "m"),
            LlmResponse('{"addressed": true, "confidence": 0.5}', (), "m"),  # below 0.7: not addressed
            LlmResponse("RAISE", (), "m"),
        ]
    )
    rows = await mb.run_classifier(fake, ["ollama/x"], cases)
    assert [r.ok for r in rows] == [True, True, False, False]
    assert rows[3].error == "LlmError" and rows[3].got is None
    prompt = fake.requests[1][1][0].content
    assert "Eva" in prompt and "How does it work?" in prompt


def test_classifier_cases_are_balanced() -> None:
    labels = [c.addressed for c in mb.CLASSIFIER_CASES]
    assert labels.count(True) == labels.count(False) == 6


# ---------------------------------------------------------------- summary and files


def _task(model: str, task: str, ok: bool, cost: float | None = 0.0) -> dict[str, object]:
    return {
        "model": model, "run": 1, "task": task, "ok": ok, "reason": "", "tool_calls": 2, "llm_calls": 3,
        "input_tokens": 100, "output_tokens": 10, "first_token_ms": [100, 300], "llm_ms": 900,
        "wall_ms": 4_000, "cost_usd": cost, "blocked": 0,
    }  # fmt: skip


def _cls(model: str, expected: bool, ok: bool, ms: int, error: str | None = None) -> dict[str, object]:
    return {
        "model": model, "case": 0, "expected": expected, "got": expected if ok else not expected, "ok": ok,
        "latency_ms": ms, "within_budget": ms <= 300, "error": error,
    }  # fmt: skip


def test_summarize_tables() -> None:
    tasks = [_task("m1", "a", True), _task("m1", "f", True), _task("m2", "a", False, None)]
    classifier = [_cls("m1", True, True, 200), _cls("m1", False, False, 900, "LlmError")]
    out = mb.summarize(tasks, classifier)
    assert "| m1 | 2/2 | 2/10 | 1/1 | 2.0 | 200 | 300 | 4 | 4 | 110 | 0.0000 |" in out
    assert "| m2 | 0/1 | 0/10 | 0/0 |" in out and "unknown |" in out
    assert "| a) Show me customer Acme's invoices | 1/1 | 0/1 |" in out
    assert "| m1 | 1/2 | 1/1 | 0/1 | 550 | 830 | 1/2 | 1 |" in out
    assert mb.summarize([], []) == ""


def test_load_results_from_json_and_from_log(tmp_path: Path) -> None:
    results = mb.Results("s", ["m1"], 1, [_task("m1", "a", True)], [_cls("m1", True, True, 100)])
    f = tmp_path / "results.json"
    f.write_text(json.dumps(results.__dict__, indent=1), encoding="utf-8")
    assert mb.load_results(f) == (results.tasks, results.classifier)
    log = tmp_path / "run.log"
    log.write_text(
        "noise\n"
        + json.dumps({"task_row": _task("m1", "a", True)})
        + "\n"
        + json.dumps({"classifier_row": _cls("m1", True, True, 100)})
        + "\n",
        encoding="utf-8",
    )
    tasks, classifier = mb.load_results(log)
    assert len(tasks) == 1 and len(classifier) == 1


async def test_cli_summarize_and_rejects_unknown_tasks(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    log = tmp_path / "run.log"
    log.write_text(json.dumps({"task_row": _task("m1", "a", True)}) + "\n", encoding="utf-8")
    assert await mb._main(["--summarize", str(log)]) == 0
    assert "| m1 | 1/1 |" in capsys.readouterr().out
    with pytest.raises(SystemExit):
        await mb._main(["--tasks", "az"])


async def test_run_browser_meters_each_task_and_judges_it(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    from demo_agent.spikes.browser import RunRecord
    from demo_agent.spikes.browser_bench import Verdict

    resets: list[str] = []

    async def fake_reset(base_url: str) -> None:
        resets.append(base_url)

    async def fake_run_task(task, model, llm, base_url, secrets, out_root):  # type: ignore[no-untyped-def]
        await llm.complete(model, [])
        return RunRecord(run_id="r", task=task, model=model, strong_model=model, wall_ms=1234)

    async def fake_judge(task_id, record, ctx):  # type: ignore[no-untyped-def]
        return Verdict(task_id == "a", "checked")

    monkeypatch.setattr(mb, "reset_fixture", fake_reset)
    monkeypatch.setattr(mb, "run_task", fake_run_task)
    monkeypatch.setattr(mb, "judge", fake_judge)
    fake = FakeLlmProvider([LlmResponse("", (), "m", input_tokens=7, output_tokens=3, first_token_ms=9)] * 4)
    rows = await mb.run_browser(
        fake, ["paid/m"], 2, ["a", "f"], "http://fixture", tmp_path / "v.json", PRICES
    )
    assert [(r.run, r.task, r.ok) for r in rows] == [
        (1, "a", True),
        (1, "f", False),
        (2, "a", True),
        (2, "f", False),
    ]
    assert len(resets) == 4 and rows[0].first_token_ms == [9] and rows[0].wall_ms == 1234
    assert capsys.readouterr().out.count('"task_row"') == 4
