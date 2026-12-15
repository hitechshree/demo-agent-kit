"""Screen capture for the LiveKit `product` track (docs/build/04-worker.md section 8, ADR 0003).

Two sources behind one interface:
- `CdpScreencast`: Chromium's `Page.startScreencast` (JPEG frames over CDP), works headless on any OS.
- `XvfbCapture`: Chromium headed on an Xvfb display, captured by ffmpeg `x11grab` as raw I420 (Linux only).

`ScreenPublisher` turns either stream into frames on an `rtc.VideoSource`: at most `fps` frames per second,
the newest frame wins, and the last frame is sent again after 500 ms without a new one (keep-alive).
"""

from __future__ import annotations

import asyncio
import base64
import io
import shutil
import sys
import time
from collections.abc import AsyncIterator, Awaitable, Callable
from dataclasses import dataclass
from typing import Any, Protocol

import structlog
from livekit import rtc
from PIL import Image
from playwright.async_api import Page

log = structlog.get_logger(__name__)

TRACK_NAME = "product"
KEEPALIVE_S = 0.5
MAX_BITRATE_BPS = 2_500_000
TARGET_FPS = {"widget": 20, "meeting": 15}
JPEG_QUALITY = 80
_END: Any = object()


@dataclass(frozen=True)
class ScreenFrame:
    """One captured frame: RGBA (CDP) or I420 (x11grab) pixels, and when it reached this process."""

    width: int
    height: int
    pixels: bytes
    fmt: rtc.VideoBufferType.ValueType
    received_at: float  # time.time() when the frame arrived from the source

    def to_video_frame(self) -> rtc.VideoFrame:
        frame = rtc.VideoFrame(self.width, self.height, self.fmt, self.pixels)
        return frame if self.fmt == rtc.VideoBufferType.I420 else frame.convert(rtc.VideoBufferType.I420)

    def luma(self, x: int, y: int) -> int:
        """Brightness 0-255 of one pixel (used by the delay bench to read the overlay's time strip)."""
        if self.fmt == rtc.VideoBufferType.I420:
            return self.pixels[y * self.width + x]
        r, g, b = self.pixels[(y * self.width + x) * 4 : (y * self.width + x) * 4 + 3]
        return (299 * r + 587 * g + 114 * b) // 1000


class FrameSource(Protocol):
    async def start(self) -> None: ...

    async def stop(self) -> None: ...

    def frames(self) -> AsyncIterator[ScreenFrame]: ...


def decode_jpeg(data: bytes, received_at: float) -> ScreenFrame:
    with Image.open(io.BytesIO(data)) as img:
        rgba = img.convert("RGBA")
        return ScreenFrame(rgba.width, rgba.height, rgba.tobytes(), rtc.VideoBufferType.RGBA, received_at)


class CdpSender(Protocol):
    def on(self, event: str, handler: Callable[[dict[str, Any]], None]) -> None: ...

    async def send(self, method: str, params: dict[str, Any] | None = None) -> dict[str, Any]: ...


class CdpScreencast:
    """`Page.startScreencast`; each frame is acknowledged at once so Chromium keeps producing them.

    Frames are decoded one at a time in a worker thread. When decoding falls behind, the oldest waiting frame
    is dropped: a live view wants the newest screen, not every screen.
    """

    def __init__(
        self,
        page: Page | None,
        *,
        max_width: int = 1280,
        max_height: int = 800,
        quality: int = JPEG_QUALITY,
        backlog: int = 2,
        cdp: CdpSender | None = None,
    ) -> None:
        self._page = page
        self._cdp = cdp
        self._params = {
            "format": "jpeg",
            "quality": quality,
            "maxWidth": max_width,
            "maxHeight": max_height,
            "everyNthFrame": 1,
        }
        self._raw: asyncio.Queue[tuple[str, float]] = asyncio.Queue(maxsize=backlog)
        self._tasks: set[asyncio.Task[Any]] = set()
        self.dropped = 0
        self._stopped = asyncio.Event()

    async def start(self) -> None:
        if self._cdp is None:
            if self._page is None:
                raise ValueError("CdpScreencast needs a page or a CDP session")
            self._cdp = await self._page.context.new_cdp_session(self._page)
        self._cdp.on("Page.screencastFrame", self._on_frame)
        await self._cdp.send("Page.startScreencast", self._params)

    async def stop(self) -> None:
        self._stopped.set()
        if self._cdp is not None:
            try:
                await self._cdp.send("Page.stopScreencast")
            except Exception as exc:  # the page may already be gone; stopping must not fail
                log.info("screencast.stop_failed", error=type(exc).__name__)
        for task in list(self._tasks):
            task.cancel()

    def _on_frame(self, params: dict[str, Any]) -> None:
        received = time.time()
        self._track(asyncio.ensure_future(self._ack(int(params["sessionId"]))))
        if self._raw.full():
            self._raw.get_nowait()
            self.dropped += 1
        self._raw.put_nowait((str(params["data"]), received))

    async def _ack(self, session_id: int) -> None:
        if self._cdp is not None and not self._stopped.is_set():
            await self._cdp.send("Page.screencastFrameAck", {"sessionId": session_id})

    def _track(self, task: asyncio.Task[Any]) -> None:
        self._tasks.add(task)
        task.add_done_callback(self._tasks.discard)

    async def frames(self) -> AsyncIterator[ScreenFrame]:
        stop = asyncio.ensure_future(self._stopped.wait())
        try:
            while not self._stopped.is_set():
                get = asyncio.ensure_future(self._raw.get())
                done, _ = await asyncio.wait({get, stop}, return_when=asyncio.FIRST_COMPLETED)
                if get not in done:
                    get.cancel()
                    return
                data, received = get.result()
                yield await asyncio.to_thread(decode_jpeg, base64.b64decode(data), received)
        finally:
            stop.cancel()


class XvfbCapture:
    """ffmpeg `x11grab` of an Xvfb display as raw I420 (Chromium runs headed there, in kiosk mode)."""

    def __init__(self, display: str = ":99", width: int = 1280, height: int = 800, fps: int = 20) -> None:
        self.display, self.width, self.height, self.fps = display, width, height, fps
        self._proc: asyncio.subprocess.Process | None = None

    @staticmethod
    def available() -> bool:
        return sys.platform.startswith("linux") and all(shutil.which(b) for b in ("ffmpeg", "Xvfb"))

    def command(self) -> list[str]:
        return [
            "ffmpeg", "-loglevel", "error", "-f", "x11grab", "-draw_mouse", "0",
            "-video_size", f"{self.width}x{self.height}", "-framerate", str(self.fps), "-i", self.display,
            "-pix_fmt", "yuv420p", "-f", "rawvideo", "pipe:1",
        ]  # fmt: skip

    async def start(self) -> None:
        self._proc = await asyncio.create_subprocess_exec(*self.command(), stdout=asyncio.subprocess.PIPE)

    async def stop(self) -> None:
        if self._proc is not None and self._proc.returncode is None:
            self._proc.terminate()
            await self._proc.wait()

    async def frames(self) -> AsyncIterator[ScreenFrame]:
        if self._proc is None or self._proc.stdout is None:
            raise RuntimeError("XvfbCapture not started")
        async for frame in read_i420(self._proc.stdout, self.width, self.height):
            yield frame


async def read_i420(stream: asyncio.StreamReader, width: int, height: int) -> AsyncIterator[ScreenFrame]:
    size = width * height * 3 // 2
    while True:
        try:
            data = await stream.readexactly(size)
        except asyncio.IncompleteReadError:
            return
        yield ScreenFrame(width, height, data, rtc.VideoBufferType.I420, time.time())


def xvfb_launch_args(width: int = 1280, height: int = 800) -> list[str]:
    """Extra Chromium flags for the Xvfb source: no browser UI, window exactly at the captured area."""
    return ["--kiosk", f"--window-size={width},{height}", "--window-position=0,0"]


class VideoSink(Protocol):
    def capture_frame(self, frame: rtc.VideoFrame, *, timestamp_us: int = 0) -> None: ...


Published = Callable[[ScreenFrame, float, bool], Awaitable[None] | None]


class ScreenPublisher:
    """Feeds a video source: newest frame first, capped at `fps`, last frame repeated after KEEPALIVE_S."""

    def __init__(self, sink: VideoSink, fps: int, *, on_published: Published | None = None) -> None:
        self._sink = sink
        self._interval = 1.0 / fps
        self._on_published = on_published
        self._latest: ScreenFrame | None = None
        self._fresh = asyncio.Event()
        self.published = 0
        self.repeats = 0

    async def run(self, frames: AsyncIterator[ScreenFrame]) -> None:
        reader = asyncio.ensure_future(self._read(frames))
        last: ScreenFrame | None = None
        sent_at = 0.0
        try:
            while not (reader.done() and not self._fresh.is_set()):
                try:
                    await asyncio.wait_for(self._fresh.wait(), timeout=KEEPALIVE_S)
                except TimeoutError:
                    if last is not None:
                        await self._send(last, repeat=True)
                    continue
                await asyncio.sleep(max(0.0, sent_at + self._interval - time.monotonic()))
                self._fresh.clear()
                frame, self._latest = self._latest, None
                if frame is None:
                    continue
                sent_at = time.monotonic()
                await self._send(frame, repeat=False)
                last = frame
        finally:
            reader.cancel()

    async def _read(self, frames: AsyncIterator[ScreenFrame]) -> None:
        async for frame in frames:
            self._latest = frame
            self._fresh.set()

    async def _send(self, frame: ScreenFrame, *, repeat: bool) -> None:
        video = await asyncio.to_thread(frame.to_video_frame)
        self._sink.capture_frame(video, timestamp_us=time.monotonic_ns() // 1000)
        if repeat:
            self.repeats += 1
        else:
            self.published += 1
        if self._on_published is not None:
            result = self._on_published(frame, time.time(), repeat)
            if result is not None:
                await result


async def publish_product_track(room: rtc.Room, width: int, height: int, fps: int) -> rtc.VideoSource:
    """Publish the `product` screen-share track (no simulcast, 2.5 Mbps). Feed it with ScreenPublisher."""
    source = rtc.VideoSource(width, height, is_screencast=True)
    track = rtc.LocalVideoTrack.create_video_track(TRACK_NAME, source)
    options = rtc.TrackPublishOptions(
        source=rtc.TrackSource.SOURCE_SCREENSHARE,
        simulcast=False,
        video_encoding=rtc.VideoEncoding(max_bitrate=MAX_BITRATE_BPS, max_framerate=float(fps)),
    )
    await room.local_participant.publish_track(track, options)
    return source
