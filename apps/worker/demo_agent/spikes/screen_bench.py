"""Screen-streaming spike (task 0.7): achieved fps and capture delay of the `product` track sources.

`uv run python -m demo_agent.spikes.screen_bench --source cdp --seconds 30`

Starts a private fixture app with the timestamp overlay (FIXTURE_TS_OVERLAY=1), signs in, and streams the page
through a source (`cdp`, or `xvfb` on Linux with Xvfb + ffmpeg) into `ScreenPublisher` and a real
`rtc.VideoSource`. Each published frame carries the page's own paint clock in the overlay's black/white strip,
so per frame:
- capture delay = frame received in this process - page clock in that frame
- publish delay = frame handed to the LiveKit video source (I420) - page clock in that frame
WebRTC encode, network and decode in the viewer are not included (no room here: BLOCKERS.md B-003).
Results go to docs/spikes/screen/results-<stamp>.json.
"""

from __future__ import annotations

import argparse
import asyncio
import contextlib
import json
import os
import secrets
import shutil
import socket
import subprocess
import sys
import time
from collections.abc import AsyncIterator, Iterator
from contextlib import asynccontextmanager, contextmanager
from dataclasses import asdict, dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

import httpx
from livekit import rtc

from demo_agent.browser.guardrails import Guardrails
from demo_agent.browser.login import login
from demo_agent.browser.runtime import BrowserRuntime
from demo_agent.browser.screencast import (
    STOP_TIMEOUT_S,
    TARGET_FPS,
    CdpScreencast,
    FrameSource,
    ScreenFrame,
    ScreenPublisher,
    XvfbCapture,
)
from demo_agent.knowledge.map_client import load_map
from demo_agent.providers.secrets import LoginCredential
from demo_agent.spikes.browser import FIXTURE_MAP
from demo_agent.spikes.stats import percentile

REPO_ROOT = Path(__file__).resolve().parents[4]
FIXTURE_APP = REPO_ROOT / "apps" / "fixture-app"
RESULTS_DIR = REPO_ROOT / "docs" / "spikes" / "screen"
TS_CELL_PX = 12  # apps/fixture-app/src/html.ts TS_CELL_PX / TS_CELLS
TS_CELLS = 34
MIN_CONTRAST = 100  # white minus black calibration cell, in luma levels
WRAP_MS = 2**32
CLOCK_SLACK_MS = 1000
STARTUP_TIMEOUT_S = 20.0
PAGES = ("/", "/customers", "/reports", "/invoices")


def read_page_clock(frame: ScreenFrame) -> int | None:
    """Low 32 bits of the page's Date.now() from the overlay strip, or None if the strip is not readable."""
    y = frame.height - TS_CELL_PX // 2
    if y < 0 or frame.width < TS_CELLS * TS_CELL_PX:
        return None
    levels = [frame.luma(TS_CELL_PX // 2 + i * TS_CELL_PX, y) for i in range(TS_CELLS)]
    white, black = levels[0], levels[1]
    if white - black < MIN_CONTRAST:
        return None
    threshold = (white + black) // 2
    value = 0
    for level in levels[2:]:
        value = (value << 1) | (1 if level < threshold else 0)
    return value


def unwrap_ms(low32: int, now_ms: int) -> int:
    """The full millisecond time whose low 32 bits are `low32`, at most CLOCK_SLACK_MS after `now_ms`.

    The slack keeps a frame whose paint time reads slightly later than `now_ms` (coarse clocks) close to now
    instead of 49.7 days in the past; such frames show up as small negative delays.
    """
    ref = now_ms + CLOCK_SLACK_MS
    return ref - ((ref - low32) % WRAP_MS)


@dataclass
class FrameRow:
    published_at: float
    capture_ms: float | None
    publish_ms: float | None
    repeat: bool


@dataclass
class RunResult:
    source: str
    seconds: float
    target_fps: int
    width: int = 0
    height: int = 0
    frames_published: int = 0
    repeats: int = 0
    dropped: int = 0
    undecodable: int = 0
    unreadable: int = 0
    rows: list[FrameRow] = field(default_factory=list)

    def summary(self) -> dict[str, Any]:
        fresh = [r for r in self.rows if not r.repeat]
        cap = [r.capture_ms for r in fresh if r.capture_ms is not None]
        pub = [r.publish_ms for r in fresh if r.publish_ms is not None]
        return {
            "source": self.source,
            "resolution": f"{self.width}x{self.height}",
            "target_fps": self.target_fps,
            "achieved_fps": round(self.frames_published / self.seconds, 1) if self.seconds else 0.0,
            "repeats": self.repeats,
            "dropped_before_decode": self.dropped,
            "undecodable_frames": self.undecodable,
            "unreadable_frames": self.unreadable,
            **{f"capture_ms_p{q}": _r(percentile(cap, q / 100)) for q in (50, 90, 99)},
            **{f"publish_ms_p{q}": _r(percentile(pub, q / 100)) for q in (50, 90, 99)},
        }


def _r(value: float | None) -> float | None:
    return None if value is None else round(value, 1)


def _free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])


@contextmanager
def fixture_app(credential: LoginCredential) -> Iterator[str]:
    node = shutil.which("node")
    if node is None:
        raise RuntimeError("node is required to run apps/fixture-app")
    port = _free_port()
    env = {
        **os.environ,
        "PORT": str(port),
        "FIXTURE_USER": credential.username,
        "FIXTURE_PASS": credential.password,
        "FIXTURE_TS_OVERLAY": "1",
    }
    proc = subprocess.Popen(  # noqa: S603 - fixed argv: node from PATH running the repo's fixture app
        [node, "src/main.ts"], cwd=FIXTURE_APP, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL
    )
    url = f"http://127.0.0.1:{port}"
    try:
        _wait_healthy(proc, url)
        yield url
    finally:
        proc.terminate()
        try:
            proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()


def _wait_healthy(proc: subprocess.Popen[bytes], url: str) -> None:
    deadline = time.monotonic() + STARTUP_TIMEOUT_S
    while True:
        if proc.poll() is not None:
            raise RuntimeError(f"fixture app exited during startup (code {proc.returncode})")
        try:
            if httpx.get(f"{url}/health", timeout=1).status_code == 200:
                return
        except httpx.HTTPError:
            pass
        if time.monotonic() > deadline:
            raise RuntimeError("fixture app did not start")
        time.sleep(0.2)


@asynccontextmanager
async def running_fixture_app(credential: LoginCredential) -> AsyncIterator[str]:
    """`fixture_app` with its blocking start and stop moved off the event loop."""
    manager = fixture_app(credential)
    url = await asyncio.to_thread(manager.__enter__)
    try:
        yield url
    finally:
        await asyncio.to_thread(manager.__exit__, None, None, None)


async def measure(
    source_name: str, seconds: float, fps: int, navigate_every_s: float, display: str
) -> RunResult:
    # Throwaway login that exists only in this process's fixture app.
    credential = LoginCredential(username="bench@fixture.test", password=secrets.token_urlsafe(18))
    result = RunResult(source=source_name, seconds=seconds, target_fps=fps)
    async with running_fixture_app(credential) as url:
        product_map = load_map(FIXTURE_MAP, url)
        guard = Guardrails(product_map.forbidden, product_map.url_allowlist, product_map.base_url, "widget")
        runtime = BrowserRuntime(product_map, guard, lambda _kind, _payload: None)
        page = await runtime.start(display=display if source_name == "xvfb" else None)
        try:
            await login(page, product_map, credential)
            source: FrameSource = (
                CdpScreencast(
                    page, max_width=product_map.viewport_width, max_height=product_map.viewport_height
                )
                if source_name == "cdp"
                else XvfbCapture(display, product_map.viewport_width, product_map.viewport_height, fps)
            )
            await _stream(source, page, url, result, seconds, fps, navigate_every_s)
            result.dropped = getattr(source, "dropped", 0)
            result.undecodable = getattr(source, "undecodable", 0)
        finally:
            await runtime.close()
    return result


async def _stream(
    source: FrameSource,
    page: Any,
    base_url: str,
    result: RunResult,
    seconds: float,
    fps: int,
    navigate_every_s: float,
) -> None:
    video = rtc.VideoSource(page.viewport_size["width"], page.viewport_size["height"], is_screencast=True)

    def on_published(frame: ScreenFrame, at: float, repeat: bool) -> None:
        result.width, result.height = frame.width, frame.height
        low = read_page_clock(frame)
        if low is None:
            result.unreadable += 0 if repeat else 1
            result.rows.append(FrameRow(at, None, None, repeat))
            return
        painted = unwrap_ms(low, int(frame.received_at * 1000)) / 1000
        result.rows.append(
            FrameRow(
                at, round((frame.received_at - painted) * 1000, 1), round((at - painted) * 1000, 1), repeat
            )
        )

    publisher = ScreenPublisher(video, fps, on_published=on_published)
    await source.start()
    runner = asyncio.ensure_future(publisher.run(source.frames()))
    try:
        started = time.monotonic()
        i = 0
        while (left := seconds - (time.monotonic() - started)) > 0:
            await asyncio.wait({runner}, timeout=min(left, navigate_every_s or left))
            if runner.done():
                runner.result()  # the publisher stopped early: raise its error instead of reporting 0 fps
                raise RuntimeError("frame source ended before the run finished")
            if navigate_every_s and time.monotonic() - started < seconds:
                i += 1
                await page.goto(base_url + PAGES[i % len(PAGES)])
    finally:
        await source.stop()
        try:
            await asyncio.wait_for(runner, timeout=STOP_TIMEOUT_S)  # ends on its own once the source stops
        except TimeoutError:
            runner.cancel()
            with contextlib.suppress(asyncio.CancelledError):
                await runner
        finally:
            await video.aclose()
    result.frames_published, result.repeats = publisher.published, publisher.repeats


def print_table(summaries: list[dict[str, Any]]) -> None:
    cols = ["source", "resolution", "target_fps", "achieved_fps", "capture_ms_p50", "capture_ms_p90",
            "publish_ms_p50", "publish_ms_p90", "publish_ms_p99", "repeats", "dropped_before_decode",
            "unreadable_frames"]  # fmt: skip
    print("| " + " | ".join(cols) + " |")
    print("|" + " --- |" * len(cols))
    for s in summaries:
        print("| " + " | ".join("-" if s.get(c) is None else str(s[c]) for c in cols) + " |")


def parse_args(argv: list[str]) -> argparse.Namespace:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--source", choices=("cdp", "xvfb"), nargs="+", default=["cdp"])
    p.add_argument("--seconds", type=float, default=30.0)
    p.add_argument("--fps", type=int, default=TARGET_FPS["widget"])
    p.add_argument(
        "--navigate-every", type=float, default=0.0, help="seconds between page changes (0 = none)"
    )
    p.add_argument("--display", default=":99", help="X display for --source xvfb")
    return p.parse_args(argv)


async def _main(argv: list[str]) -> int:
    args = parse_args(argv)
    runs = []
    for name in args.source:
        if name == "xvfb" and not XvfbCapture.available():
            print("xvfb: skipped (needs Linux with Xvfb and ffmpeg)", file=sys.stderr)
            continue
        runs.append(await measure(name, args.seconds, args.fps, args.navigate_every, args.display))
    summaries = [r.summary() for r in runs]
    print_table(summaries)
    RESULTS_DIR.mkdir(parents=True, exist_ok=True)
    out = RESULTS_DIR / f"results-{datetime.now(UTC).strftime('%Y%m%d-%H%M%S')}.json"
    payload = {"args": vars(args), "summaries": summaries, "runs": [asdict(r) for r in runs]}
    out.write_bytes(json.dumps(payload, indent=1).encode("utf-8"))
    print(f"results: {out}")
    return 0


if __name__ == "__main__":
    sys.exit(asyncio.run(_main(sys.argv[1:])))
