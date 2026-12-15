from __future__ import annotations

import os
from pathlib import Path

import pytest

from demo_agent import health, main


def test_missing_heartbeat_is_unhealthy(tmp_path: Path) -> None:
    assert not health.is_healthy(tmp_path / "missing")


def test_fresh_heartbeat_is_healthy(tmp_path: Path) -> None:
    beat = tmp_path / "beat"
    beat.touch()
    assert health.is_healthy(beat)


def test_stale_heartbeat_is_unhealthy(tmp_path: Path) -> None:
    beat = tmp_path / "beat"
    beat.touch()
    old = beat.stat().st_mtime - 60
    os.utime(beat, (old, old))
    assert not health.is_healthy(beat, max_age_s=15)


async def test_heartbeat_loop_touches_file(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    beat = tmp_path / "beat"
    monkeypatch.setattr(main, "HEARTBEAT_FILE", beat)
    await main.heartbeat_forever(0, iterations=2)
    assert beat.exists()


def test_health_main_exit_code(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(health, "HEARTBEAT_FILE", tmp_path / "missing")
    with pytest.raises(SystemExit) as exc:
        health.main()
    assert exc.value.code == 1
