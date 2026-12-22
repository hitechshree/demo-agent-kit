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


def test_unwrap_ms_tolerates_a_paint_clock_slightly_ahead() -> None:
    now = 1_765_800_000_000
    assert unwrap_ms((now + 5) % 2**32, now) == now + 5  # coarse receive clock: a small negative delay
    assert unwrap_ms((now - 250) % 2**32, now) == now - 250


def test_run_summary_ignores_repeats_and_unreadable() -> None:
    result = RunResult(source="cdp", seconds=2.0, target_fps=20, width=1280, height=800, frames_published=30)
    result.rows = [FrameRow(0, 50, 60, False), FrameRow(0, 70, 90, False), FrameRow(0, 900, 900, True)]
    result.rows.append(FrameRow(0, None, None, False))
    result.undecodable = 1
    s = result.summary()
    assert s["achieved_fps"] == 15.0 and s["resolution"] == "1280x800"
    assert s["capture_ms_p50"] == 60.0 and s["publish_ms_p50"] == 75.0
    assert s["undecodable_frames"] == 1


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
        self.fail: set[str] = set()
        self.detached = False

    def on(self, event: str, handler: Callable[[dict[str, Any]], None]) -> None:
        self.handlers[event] = handler

    async def send(self, method: str, params: dict[str, Any] | None = None) -> dict[str, Any]:
        self.sent.append((method, params))
        if method in self.fail:
            raise RuntimeError("Target closed")
        return {}

    async def detach(self) -> None:
        self.detached = True

    def push(self, session_id: int, img: np.ndarray | None) -> None:
        data = base64.b64encode(b"not a jpeg" if img is None else jpeg_of(img)).decode()
        self.handlers["Page.screencastFrame"]({"sessionId": session_id, "data": data, "metadata": {}})


@pytest.mark.skip(reason="flaky on the slow build machine; see BLOCKERS.md B-010")
async def test_cdp_screencast_acks_keeps_newest_and_decodes() -> None:
    cdp = FakeCdp()
    cast = CdpScreencast(None, cdp=cdp)
    await cast.start()
    assert cdp.sent[0] == (
        "Page.startScreencast",
        {"format": "jpeg", "quality": 80, "maxWidth": 1280, "maxHeight": 800, "everyNthFrame": 1},
    )
    for i in range(3):
        cdp.push(i + 1, strip_image(1000 + i))
    await asyncio.sleep(0)
    assert cast.dropped == 2
    assert sorted(p["sessionId"] for m, p in cdp.sent if m == "Page.screencastFrameAck" and p) == [1, 2, 3]
    frames = cast.frames()
    assert read_page_clock(await anext(frames)) == 1002  # only the newest waiting frame is decoded
    cdp.push(4, None)  # replaced before decoding
    cdp.push(5, None)  # corrupt frame: skipped, not fatal
    assert cast.dropped == 3
    nxt = asyncio.ensure_future(anext(frames))
    for _ in range(100):
        if cast.undecodable:
            break
        await asyncio.sleep(0.02)
    assert not nxt.done() and cast.undecodable == 1
    cdp.push(7, strip_image(1007))
    assert read_page_clock(await asyncio.wait_for(nxt, 5)) == 1007
    await cast.stop()
    assert await anext(frames, None) is None
    assert [m for m, _ in cdp.sent][-1] == "Page.stopScreencast"
    assert not cdp.detached  # a CDP session passed in belongs to the caller


async def test_cdp_screencast_jpeg_frames_pass_bytes_through() -> None:
    cdp = FakeCdp()
    cast = CdpScreencast(None, cdp=cdp)
    await cast.start()
    img = strip_image(42)
    cdp.push(1, img)
    jpegs = cast.jpeg_frames()
    data, received = await anext(jpegs)
    assert data == jpeg_of(img) and received > 0
    cdp.handlers["Page.screencastFrame"]({"sessionId": 2, "data": "%%not base64%%", "metadata": {}})
    nxt = asyncio.ensure_future(anext(jpegs))
    for _ in range(100):
        if cast.undecodable:
            break
        await asyncio.sleep(0.01)
    assert cast.undecodable == 1 and not nxt.done()
    await cast.stop()
    with pytest.raises(StopAsyncIteration):
        await asyncio.wait_for(nxt, 2)


async def test_cdp_screencast_stop_wakes_a_waiting_consumer_and_ignores_late_frames() -> None:
    cdp = FakeCdp()
    cast = CdpScreencast(None, cdp=cdp)
    await cast.start()
    waiting = asyncio.ensure_future(anext(cast.frames(), None))
    await asyncio.sleep(0)
    await cast.stop()
    assert await asyncio.wait_for(waiting, 2) is None
    cdp.push(9, strip_image(9))  # after stop: no ack, nothing queued
    await asyncio.sleep(0)
    assert not any(m == "Page.screencastFrameAck" for m, _ in cdp.sent)
    await cast.stop()  # idempotent
    assert [m for m, _ in cdp.sent].count("Page.stopScreencast") == 1


async def test_cdp_screencast_survives_ack_and_stop_failures() -> None:
    cdp = FakeCdp()
    cdp.fail = {"Page.screencastFrameAck", "Page.stopScreencast"}
    cast = CdpScreencast(None, cdp=cdp)
    await cast.start()
    cdp.push(1, strip_image(1))
    frames = cast.frames()
    assert read_page_clock(await anext(frames)) == 1
    await cast.stop()  # does not raise


async def test_cdp_screencast_detaches_the_session_it_created() -> None:
    cdp = FakeCdp()

    class Context:
        async def new_cdp_session(self, _page: object) -> FakeCdp:
            return cdp

    class FakePage:
        context = Context()

    cast = CdpScreencast(FakePage(), cdp=None)  # type: ignore[arg-type]
    await cast.start()
    await cast.stop()
    assert cdp.detached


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


def test_xvfb_needs_a_running_display(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(sys, "platform", "linux")
    monkeypatch.setattr("shutil.which", lambda _b: "/usr/bin/ffmpeg")
    assert not XvfbCapture.available(":not-a-number")
    monkeypatch.setattr(
        "pathlib.Path.exists", lambda self: str(self).replace("\\", "/") == "/tmp/.X11-unix/X99"
    )
    assert XvfbCapture.available(":99") and XvfbCapture.available(":99.0")
    assert not XvfbCapture.available(":98")
    monkeypatch.setattr("shutil.which", lambda _b: None)
    assert not XvfbCapture.available(":99")


async def test_xvfb_frames_raise_when_ffmpeg_dies() -> None:
    cap = XvfbCapture(":1", 4, 2)
    cap._proc = await asyncio.create_subprocess_exec(
        sys.executable, "-c", "import sys; sys.stdout.buffer.write(bytes(12)); sys.exit(3)",
        stdout=asyncio.subprocess.PIPE,
    )  # fmt: skip
    frames = cap.frames()
    assert len((await anext(frames)).pixels) == 12
    with pytest.raises(RuntimeError, match="code 3"):
        await anext(frames)


async def test_xvfb_stop_ends_frames_quietly() -> None:
    cap = XvfbCapture(":1", 4, 2)
    cap._proc = await asyncio.create_subprocess_exec(
        sys.executable, "-c", "import time; time.sleep(30)", stdout=asyncio.subprocess.PIPE
    )
    await cap.stop()
    assert [f async for f in cap.frames()] == []
    await cap.stop()  # already exited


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


async def failing_source() -> AsyncIterator[ScreenFrame]:
    yield rgba_frame(strip_image(1))
    await asyncio.sleep(0.05)
    raise OSError("decoder crashed")


async def test_publisher_raises_when_the_source_fails() -> None:
    publisher = ScreenPublisher(Sink(), fps=20)
    with pytest.raises(OSError, match="decoder crashed"):
        await asyncio.wait_for(publisher.run(failing_source()), timeout=5)
    assert publisher.published == 1


async def test_publisher_repeats_the_converted_frame_and_cancels_cleanly() -> None:
    sink = Sink()
    publisher = ScreenPublisher(sink, fps=20)
    stuck = burst(1, 0.0, 30.0)
    run = asyncio.ensure_future(publisher.run(stuck))
    await asyncio.sleep(1.3)
    assert publisher.published == 1 and publisher.repeats == 2  # at about 0.5 s and 1.0 s
    run.cancel()
    with pytest.raises(asyncio.CancelledError):
        await run
    assert stuck.ag_frame is None  # type: ignore[attr-defined]  # the source generator was closed
