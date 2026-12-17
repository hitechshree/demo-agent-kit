"""Explorer progress: pages visited, patterns found, queue and ETA (task 3.1 item 1)."""

from __future__ import annotations

import time
from collections.abc import Callable

import structlog

from demo_agent.explore.models import ExploreProgress

log = structlog.get_logger(__name__)

ProgressSink = Callable[[ExploreProgress], None]
SECONDS_PER_HOUR = 3600.0


class ProgressTracker:
    """Computes `ExploreProgress` snapshots and hands them to a sink (log, file, or the job API transport).

    ETA = pages still expected (queued, bounded by the page cap) x mean seconds per visited page, bounded by
    the time budget left. Unknown (None) until the first page is visited.
    """

    def __init__(
        self,
        max_pages: int,
        time_budget_s: float,
        sink: ProgressSink | None = None,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._max_pages = max_pages
        self._budget = time_budget_s
        self._sink = sink
        self._clock = clock
        self._started = clock()
        self.latest = ExploreProgress(max_pages=max_pages)

    def elapsed(self) -> float:
        return max(0.0, self._clock() - self._started)

    def budget_left(self) -> float:
        return max(0.0, self._budget - self.elapsed())

    def update(self, visited: int, patterns: int, queued: int, status: str = "running") -> ExploreProgress:
        elapsed = self.elapsed()
        rate = visited / elapsed * SECONDS_PER_HOUR if visited and elapsed > 0 else None
        eta: int | None = None
        if status in ("succeeded", "failed"):
            eta = 0
        elif visited and elapsed > 0:
            remaining = min(queued, max(0, self._max_pages - visited))
            eta = int(min(remaining * (elapsed / visited), self.budget_left()))
        progress = ExploreProgress.model_validate(
            {
                "status": status,
                "pages_visited": visited,
                "patterns_found": patterns,
                "pages_queued": queued,
                "elapsed_s": round(elapsed, 2),
                "eta_seconds": eta,
                "pages_per_hour": round(rate, 1) if rate is not None else None,
                "max_pages": self._max_pages,
            }
        )
        self.latest = progress
        if self._sink is not None:
            try:
                self._sink(progress)
            except Exception as exc:  # progress reporting must never stop the exploration
                log.warning("explore.progress_sink_failed", reason=type(exc).__name__)
        return progress
