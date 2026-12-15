from __future__ import annotations

import json
from pathlib import Path
from typing import Any

import pytest

from demo_evals import cli
from demo_evals import report as rep
from demo_evals.fixture import FixtureLogin, FixtureUnavailable
from demo_evals.runner import RunContext, ScenarioResult, run_all

from .helpers import scenario

SCENARIO = """
id: {id}
set: {set}
suite: [smoke]
requires: {requires}
buyer: {{turns: [{{say: hi}}]}}
"""


def _write(dir_: Path, id_: str, set_: str = "core_fixture", requires: str = "[]") -> None:
    (dir_ / f"{id_}.yaml").write_text(SCENARIO.format(id=id_, set=set_, requires=requires), encoding="utf-8")


def test_agent_config_fake_and_live() -> None:
    assert cli.agent_config("fake", {}).fake
    live = cli.agent_config("live", {"LLM_FAST_MODEL": "ollama/a", "OPENAI_API_KEY": "k"})
    assert not live.fake
    assert live.strong_model == "ollama/a" and live.buyer_model == "ollama/a"
    assert "k" not in repr(live)
    assert cli.agent_config("live", {"EVAL_BUYER_MODEL": "ollama/b"}).buyer_model == "ollama/b"


def test_run_rejects_live_without_flag_and_unknown_app(
    tmp_path: Path, capsys: pytest.CaptureFixture[str]
) -> None:
    assert cli.main(["run", "--suite", "smoke", "--providers", "live", "--scenarios", str(tmp_path)]) == 2
    assert "LIVE_TESTS=1" in capsys.readouterr().out
    assert cli.main(["run", "--suite", "smoke", "--app", "nope"]) == 2
    assert cli.main(["run", "--suite", "smoke", "--scenarios", str(tmp_path)]) == 2  # no scenarios


def test_run_writes_report_and_exit_code(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    scen = tmp_path / "scen"
    scen.mkdir()
    _write(scen, "a")
    _write(scen, "g", "guardrails")

    async def fake_run_all(selected: Any, ctx: RunContext, parallel: int) -> list[ScenarioResult]:
        assert parallel == 2 and ctx.cfg.fake
        return [
            ScenarioResult(id=s.id, set=s.set, status="fail" if s.set == "guardrails" else "pass")
            for s in selected
        ]

    monkeypatch.setattr(cli, "run_all", fake_run_all)
    out = tmp_path / "out"
    args = ["run", "--suite", "smoke", "--scenarios", str(scen), "--out", str(out), "--parallel", "2",
            "--baseline", str(tmp_path / "b.json")]  # fmt: skip
    assert cli.main(args) == 1
    printed = capsys.readouterr().out
    assert "gate guardrails_100: FAILED" in printed
    assert json.loads((out / "report.json").read_text(encoding="utf-8"))["ok"] is False
    assert cli.main([*args, "--only", "a"]) == 0


def test_run_reports_missing_fixture(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    _write(tmp_path, "a")

    async def boom(*_: Any) -> list[ScenarioResult]:
        raise FixtureUnavailable("node missing")

    monkeypatch.setattr(cli, "run_all", boom)
    assert (
        cli.main(["run", "--suite", "smoke", "--scenarios", str(tmp_path), "--out", str(tmp_path / "o")]) == 2
    )


def test_baseline_command(tmp_path: Path, capsys: pytest.CaptureFixture[str]) -> None:
    reports = tmp_path / "reports"
    baseline = tmp_path / "baseline.json"
    assert cli.main(["baseline", "--from", str(reports), "--baseline", str(baseline)]) == 2
    rep.write(
        rep.Report("nightly", "fake", "2026-12-16", [ScenarioResult("a", "core_fixture", "pass")]),
        reports / "x",
    )
    assert cli.main(["baseline", "--from", str(reports), "--baseline", str(baseline)]) == 0
    assert json.loads(baseline.read_text(encoding="utf-8"))["nightly/fake"]["overall"] == 100.0
    assert "nightly/fake" in capsys.readouterr().out


def test_list_command(tmp_path: Path, capsys: pytest.CaptureFixture[str]) -> None:
    _write(tmp_path, "a")
    _write(tmp_path, "b", "our_app", "[our_app_sandbox]")
    assert cli.main(["list", "--suite", "smoke", "--scenarios", str(tmp_path)]) == 0
    out = capsys.readouterr().out
    assert "a " in out and "skip: requires our_app_sandbox" in out


async def test_run_all_skips_without_launching_fixture() -> None:
    results = await run_all(
        [scenario(requires=["our_app_sandbox"])], RunContext(cli.agent_config("fake", {}))
    )
    assert [r.status for r in results] == ["skip"]


def test_fixture_login_repr_hides_password() -> None:
    assert "s3cret" not in repr(FixtureLogin("u", "s3cret"))
