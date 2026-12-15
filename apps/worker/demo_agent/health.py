"""Container health probe: `python -m demo_agent.health` exits 0 when the heartbeat file is fresh."""

from __future__ import annotations

import os
import sys
import time
from pathlib import Path

HEARTBEAT_FILE = Path(os.environ.get("WORKER_HEARTBEAT_FILE", "/tmp/demo-agent-heartbeat"))  # noqa: S108
MAX_AGE_S = 15.0


def is_healthy(path: Path = HEARTBEAT_FILE, max_age_s: float = MAX_AGE_S, now: float | None = None) -> bool:
    """True when the heartbeat file exists and was touched within ``max_age_s`` seconds."""
    try:
        age = (time.time() if now is None else now) - path.stat().st_mtime
    except FileNotFoundError:
        return False
    return age <= max_age_s


def main() -> None:
    sys.exit(0 if is_healthy() else 1)


if __name__ == "__main__":
    main()
