from __future__ import annotations

import asyncio
import base64
import io
import sys
from collections.abc import AsyncIterator, Callable
from typing import Any

import numpy as np
import pytest
from livekit import rtc
from PIL import Image

from demo_agent.browser.screencast import (
    CdpScreencast,
    ScreenFrame,
    ScreenPublisher,
    XvfbCapture,
    decode_jpeg,
    read_i420,
    xvfb_launch_args,
)
from demo_agent.spikes.screen_bench import (
    TS_CELL_PX,
    TS_CELLS,
    FrameRow,
    RunResult,
    read_page_clock,
    unwrap_ms,
)

W, H = 480, 120


def strip_image(ms: int, width: int = W, height: int = H) -> np.ndarray:
    """RGB image with the fixture overlay's time strip at the bottom-left (apps/fixture-app html.ts)."""
    img = np.full((height, width, 3), 200, dtype=np.uint8)
    low = ms % 2**32
    cells = [255, 0] + [0 if (low >> (31 - i)) & 1 else 255 for i in range(32)]
    for i, level in enumerate(cells):
        img[height - TS_CELL_PX : height, i * TS_CELL_PX : (i + 1) * TS_CELL_PX] = level
    return img


def rgba_frame(img: np.ndarray, received_at: float = 0.0) -> ScreenFrame:
    rgba = np.dstack([img, np.full(img.shape[:2], 255, dtype=np.uint8)])
    return ScreenFrame(img.shape[1], img.shape[0], rgba.tobytes(), rtc.VideoBufferType.RGBA, received_at)


def jpeg_of(img: np.ndarray, quality: int = 80) -> bytes:
    buf = io.BytesIO()
    Image.fromarray(img).save(buf, format="JPEG", quality=quality)
    return buf.getvalue()


# ---------------------------------------------------------------- time strip


@pytest.mark.parametrize("ms", [1_765_800_000_123, 2**32 - 1, 0, 1])
def test_page_clock_round_trip_rgba_and_jpeg(ms: int) -> None:
    img = strip_image(ms)
    assert read_page_clock(rgba_frame(img)) == ms % 2**32
    assert read_page_clock(decode_jpeg(jpeg_of(img), 0.0)) == ms % 2**32  # survives JPEG quality 80


def test_page_clock_from_i420_luma() -> None:
    img = strip_image(1_765_800_000_456)
    i420 = rgba_frame(img).to_video_frame()
    frame = ScreenFrame(W, H, bytes(i420.data), rtc.VideoBufferType.I420, 0.0)
    assert read_page_clock(frame) == 1_765_800_000_456 % 2**32


def test_page_clock_unreadable_without_strip() -> None:
    flat = np.full((H, W, 3), 128, dtype=np.uint8)
    assert read_page_clock(rgba_frame(flat)) is None
    narrow = np.full((H, TS_CELLS * TS_CELL_PX - 1, 3), 128, dtype=np.uint8)
    assert read_page_clock(rgba_frame(narrow)) is None


def test_unwrap_ms_across_the_32_bit_boundary() -> None:
    now = 3 * 2**32 + 50
    assert unwrap_ms(40, now) == 3 * 2**32 + 40
    assert unwrap_ms(2**32 - 10, now) == 3 * 2**32 - 10  # painted just before the wrap


def test_run_summary_ignores_repeats_and_unreadable() -> None:
    result = RunResult(source="cdp", seconds=2.0, target_fps=20, width=1280, height=800, frames_published=30)
    result.rows = [FrameRow(0, 50, 60, False), FrameRow(0, 70, 90, False), FrameRow(0, 900, 900, True)]
    result.rows.append(FrameRow(0, None, None, False))
    s = result.summary()
    assert s["achieved_fps"] == 15.0 and s["resolution"] == "1280x800"
    assert s["capture_ms_p50"] == 60.0 and s["publish_ms_p50"] == 75.0


# ---------------------------------------------------------------- frames


def test_rgba_frame_converts_to_i420() -> None:
    frame = rgba_frame(strip_image(5))
    video = frame.to_video_frame()
    assert (video.width, video.height, video.type) == (W, H, rtc.VideoBufferType.I420)
    assert frame.luma(0, H - 1) > 200 and frame.luma(TS_CELL_PX, H - 1) < 50


class FakeCdp:
    def __init__(self) -> None:
        self.sent: list[tuple[str, dict[str, Any] | None]] = []
        self.handlers: dict[str, Callable[[dict[str, Any]], None]] = {}

    def on(self, event: str, handler: Callable[[dict[str, Any]], None]) -> None:
        self.handlers[event] = handler

    async def send(self, method: str, params: dict[str, Any] | None = None) -> dict[str, Any]:
        self.sent.append((method, params))
        return {}

    def push(self, session_id: int, img: np.ndarray) -> None:
        data = base64.b64encode(jpeg_of(img)).decode()
        self.handlers["Page.screencastFrame"]({"sessionId": session_id, "data": data, "metadata": {}})


async def test_cdp_screencast_acks_drops_oldest_and_decodes() -> None:
    cdp = FakeCdp()
    cast = CdpScreencast(None, cdp=cdp, backlog=2)
    await cast.start()
    assert cdp.sent[0] == (
        "Page.startScreencast",
        {"format": "jpeg", "quality": 80, "maxWidth": 1280, "maxHeight": 800, "everyNthFrame": 1},
    )
    for i in range(3):
        cdp.push(i + 1, strip_image(1000 + i))
    await asyncio.sleep(0)
    assert cast.dropped == 1
    assert sorted(p["sessionId"] for m, p in cdp.sent if m == "Page.screencastFrameAck" and p) == [1, 2, 3]
    frames = cast.frames()
    got = [await anext(frames), await anext(frames)]
    assert [read_page_clock(f) for f in got] == [1001, 1002]  # the oldest was dropped
    await cast.stop()
    assert await anext(frames, None) is None
    assert cdp.sent[-1][0] == "Page.stopScreencast"


async def test_cdp_screencast_needs_a_page_or_session() -> None:
    with pytest.raises(ValueError, match="page or a CDP session"):
        await CdpScreencast(None).start()


async def test_read_i420_yields_whole_frames_only() -> None:
    reader = asyncio.StreamReader()
    size = 4 * 2 * 3 // 2
    reader.feed_data(bytes(range(size)) + bytes(size) + b"\x01\x02")  # 2 frames + a partial one
    reader.feed_eof()
    frames = [f async for f in read_i420(reader, 4, 2)]
    assert len(frames) == 2 and all(
        f.fmt == rtc.VideoBufferType.I420 and len(f.pixels) == size for f in frames
    )


def test_xvfb_capture_command_and_platform() -> None:
    cap = XvfbCapture(":42", 1280, 800, 15)
    cmd = cap.command()
    assert cmd[:1] == ["ffmpeg"] and ":42" in cmd and "1280x800" in cmd and "yuv420p" in cmd
    assert "-framerate" in cmd and cmd[cmd.index("-framerate") + 1] == "15"
    if not sys.platform.startswith("linux"):
        assert not XvfbCapture.available()
    assert "--kiosk" in xvfb_launch_args() and "--window-size=1280,800" in xvfb_launch_args()


async def test_xvfb_frames_require_start() -> None:
    with pytest.raises(RuntimeError, match="not started"):
        await anext(XvfbCapture().frames())


# ---------------------------------------------------------------- publisher


class Sink:
    def __init__(self) -> None:
        self.frames: list[tuple[int, int]] = []

    def capture_frame(self, frame: rtc.VideoFrame, *, timestamp_us: int = 0) -> None:
        self.frames.append((frame.width, timestamp_us))


async def burst(n: int, gap_s: float, then_idle_s: float) -> AsyncIterator[ScreenFrame]:
    for i in range(n):
        yield rgba_frame(strip_image(i), received_at=float(i))
        await asyncio.sleep(gap_s)
    await asyncio.sleep(then_idle_s)


async def test_publisher_caps_fps_keeps_newest_and_repeats_when_idle() -> None:
    sink = Sink()
    seen: list[tuple[float, bool]] = []
    publisher = ScreenPublisher(
        sink, fps=10, on_published=lambda f, _at, rep: seen.append((f.received_at, rep))
    )
    await asyncio.wait_for(publisher.run(burst(20, 0.01, 1.2)), timeout=5)
    assert 2 <= publisher.published <= 6  # 20 frames in 0.2 s at 10 fps
    assert seen[[r for _, r in seen].index(False, 1)][0] > 1.0  # later sends skip to newer frames
    last_fresh = max(t for t, r in seen if not r)
    assert last_fresh == 19.0  # the final screen is always published
    assert publisher.repeats >= 1 and all(t == 19.0 for t, r in seen if r)
    assert len(sink.frames) == publisher.published + publisher.repeats


async def test_publisher_awaits_async_callbacks() -> None:
    calls: list[bool] = []

    async def on_published(_f: ScreenFrame, _at: float, repeat: bool) -> None:
        calls.append(repeat)

    publisher = ScreenPublisher(Sink(), fps=30, on_published=on_published)
    await asyncio.wait_for(publisher.run(burst(1, 0.0, 0.0)), timeout=5)
    assert calls == [False]
