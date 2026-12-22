"""Readability settings for meeting sessions (04-worker.md section 12.6).

A meeting audience watches a compressed, often small video tile: zoom the target app to
max(app.zoom_percent, 125), move the cursor 1.3x slower, use 20 px highlight labels and wait 400 ms after each
page change before narrating. Widget and link sessions keep the app's zoom and the default timings.
"""

from __future__ import annotations

from dataclasses import dataclass
from typing import Protocol

MEETING_MIN_ZOOM_PERCENT = 125
MEETING_CURSOR_SCALE = 1.3
MEETING_HIGHLIGHT_FONT_PX = 20
MEETING_AFTER_CHANGE_MS = 400
DEFAULT_HIGHLIGHT_FONT_PX = 12
MIN_ZOOM_PERCENT, MAX_ZOOM_PERCENT = 50, 300


@dataclass(frozen=True)
class Readability:
    zoom_percent: int = 100
    cursor_scale: float = 1.0
    highlight_font_px: int = DEFAULT_HIGHLIGHT_FONT_PX
    after_change_ms: int = 0


def for_channel(channel: str, app_zoom_percent: int = 100) -> Readability:
    zoom = min(max(app_zoom_percent, MIN_ZOOM_PERCENT), MAX_ZOOM_PERCENT)
    if channel != "meeting":
        return Readability(zoom_percent=zoom)
    return Readability(
        zoom_percent=max(zoom, MEETING_MIN_ZOOM_PERCENT),
        cursor_scale=MEETING_CURSOR_SCALE,
        highlight_font_px=MEETING_HIGHLIGHT_FONT_PX,
        after_change_ms=MEETING_AFTER_CHANGE_MS,
    )


class _ScriptPage(Protocol):
    async def add_init_script(self, script: str) -> object: ...

    async def evaluate(self, expression: str) -> object: ...


def zoom_script(percent: int) -> str:
    """CSS zoom on the root element; Chromium's standardized `zoom` keeps hit-testing and boxes consistent."""
    value = min(max(int(percent), MIN_ZOOM_PERCENT), MAX_ZOOM_PERCENT) / 100
    return (
        "(() => { const apply = () => { if (document.documentElement) "
        f"document.documentElement.style.zoom = '{value}'; }}; apply(); "
        "document.addEventListener('DOMContentLoaded', apply); })()"
    )


async def apply_zoom(page: _ScriptPage, percent: int) -> None:
    """Zoom the current document and every later navigation of this page. 100 % is a no-op."""
    if percent == 100:
        return
    script = zoom_script(percent)
    await page.add_init_script(script)
    await page.evaluate(script)
