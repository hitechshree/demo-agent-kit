"""CDP screencast end to end: real Chromium on the fixture app (time-strip overlay) into a VideoSource."""

from __future__ import annotations

import asyncio
import json
import shutil
from pathlib import Path
from typing import Any

import pytest

from demo_agent.browser.screencast import XvfbCapture
from demo_agent.spikes import screen_bench

pytestmark = pytest.mark.integration


@pytest.fixture
def results_dir(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> Path:
    monkeypatch.setattr(screen_bench, "RESULTS_DIR", tmp_path)
    return tmp_path


@pytest.mark.skipif(shutil.which("node") is None, reason="node not available")
async def test_cdp_stream_reads_the_page_clock_from_every_frame() -> None:
    result = await screen_bench.measure("cdp", seconds=3.0, fps=20, navigate_every_s=1.0, display=":99")
    s = result.summary()
    assert s["resolution"] == "1280x800"
    assert result.frames_published >= 10  # the clock repaints every animation frame, so frames keep coming
    # Every frame carries a readable page clock, except perhaps one painted before the overlay script ran.
    assert result.unreadable <= max(2, result.frames_published // 20)
    assert result.undecodable == 0
    # Small negative values are possible: the worker's receive clock is coarser than the page's.
    assert s["capture_ms_p50"] is not None and -50 <= s["capture_ms_p50"] < 2000
    assert s["publish_ms_p50"] >= s["capture_ms_p50"]


@pytest.mark.skipif(shutil.which("node") is None, reason="node not available")
async def test_bench_cli_writes_results(results_dir: Path, capsys: pytest.CaptureFixture[str]) -> None:
    code = await screen_bench._main(["--source", "cdp", "xvfb", "--seconds", "1.5"])
    assert code == 0
    out = capsys.readouterr().out
    assert "| cdp | 1280x800 | 20 |" in out
    payload = await asyncio.to_thread(_only_result, results_dir)
    expected = ["cdp", "xvfb"] if XvfbCapture.available() else ["cdp"]
    assert [s["source"] for s in payload["summaries"]] == expected
    assert payload["runs"][0]["rows"]


def _only_result(results_dir: Path) -> dict[str, Any]:
    files = list(results_dir.glob("results-*.json"))
    assert len(files) == 1
    payload: dict[str, Any] = json.loads(files[0].read_text(encoding="utf-8"))
    return payload
