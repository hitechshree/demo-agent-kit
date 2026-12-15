"""Settle logic (04-worker.md section 7 step 5).

Quiet = no in-flight XHR/fetch and no DOM mutations for 300 ms; give up after 5 s.
"""

from __future__ import annotations

import asyncio
import time

from playwright.async_api import Error as PlaywrightError
from playwright.async_api import Page, Request

QUIET_MS = 300
MAX_SETTLE_MS = 5000
POLL_S = 0.05
_TRACKED_TYPES = frozenset({"xhr", "fetch", "document"})
_IGNORED_TYPES = frozenset({"websocket", "eventsource"})


class NetworkTracker:
    """Counts in-flight XHR/fetch/document requests for one page (long-poll/websocket ignored)."""

    def __init__(self) -> None:
        self._inflight: set[Request] = set()
        self._last_change = time.monotonic()

    def attach(self, page: Page) -> None:
        page.on("request", self._started)
        page.on("requestfinished", self._ended)
        page.on("requestfailed", self._ended)

    def _started(self, request: Request) -> None:
        if request.resource_type in _TRACKED_TYPES and request.resource_type not in _IGNORED_TYPES:
            self._inflight.add(request)
            self._last_change = time.monotonic()

    def _ended(self, request: Request) -> None:
        if request in self._inflight:
            self._inflight.discard(request)
            self._last_change = time.monotonic()

    def quiet_for_ms(self) -> float:
        return 0.0 if self._inflight else (time.monotonic() - self._last_change) * 1000


async def _dom_quiet_ms(page: Page) -> float:
    try:
        value = await page.evaluate(
            "() => window.__demoAgentOverlay ? window.__demoAgentOverlay.quietForMs() : 1e9"
        )
    except PlaywrightError:
        return 0.0  # page is navigating
    return float(value)


async def settle(page: Page, tracker: NetworkTracker, max_ms: int = MAX_SETTLE_MS) -> bool:
    """Wait until the page is quiet. Returns False on timeout (the page may still be usable)."""
    deadline = time.monotonic() + max_ms / 1000
    try:
        await page.wait_for_load_state("load", timeout=max_ms)
    except PlaywrightError:
        return False
    while time.monotonic() < deadline:
        if tracker.quiet_for_ms() >= QUIET_MS and await _dom_quiet_ms(page) >= QUIET_MS:
            return True
        await asyncio.sleep(POLL_S)
    return False
