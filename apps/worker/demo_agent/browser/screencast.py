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
import binascii
import contextlib
import io
import shutil
import sys
import time
from collections.abc import AsyncIterator, Awaitable, Callable
from dataclasses import dataclass
from pathlib import Path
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
STOP_TIMEOUT_S = 3.0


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

    async def detach(self) -> None: ...


class CdpScreencast:
    """`Page.startScreencast`; each frame is acknowledged at once so Chromium keeps producing them.

    Only the newest undecoded frame is kept: a frame that arrives before the previous one was decoded replaces
    it (`dropped`), since a live view wants the newest screen, not every screen. Frames that fail to decode
    are skipped and counted (`undecodable`).
    """

    def __init__(
        self,
        page: Page | None,
        *,
        max_width: int = 1280,
        max_height: int = 800,
        quality: int = JPEG_QUALITY,
        cdp: CdpSender | None = None,
    ) -> None:
        self._page = page
        self._cdp = cdp
        self._owns_cdp = cdp is None
        self._params = {
            "format": "jpeg",
            "quality": quality,
            "maxWidth": max_width,
            "maxHeight": max_height,
            "everyNthFrame": 1,
        }
        self._pending: tuple[str, float] | None = None
        self._ready = asyncio.Event()
        self._stopped = False
        self._acks: set[asyncio.Task[None]] = set()
        self.dropped = 0
        self.undecodable = 0

    async def start(self) -> None:
        if self._cdp is None:
            if self._page is None:
                raise ValueError("CdpScreencast needs a page or a CDP session")
            self._cdp = await self._page.context.new_cdp_session(self._page)
        self._cdp.on("Page.screencastFrame", self._on_frame)
        await self._cdp.send("Page.startScreencast", self._params)

    async def stop(self) -> None:
        if self._stopped:
            return
        self._stopped = True
        self._ready.set()  # wakes frames(), which then ends
        for task in list(self._acks):
            task.cancel()
        if self._cdp is None:
            return
        try:
            await self._cdp.send("Page.stopScreencast")
            if self._owns_cdp:
                await self._cdp.detach()  # no more events after this
        except Exception as exc:  # the page may already be gone; stopping must not fail
            log.info("screencast.stop_failed", error=type(exc).__name__)

    def _on_frame(self, params: dict[str, Any]) -> None:
        if self._stopped:
            return
        received = time.time()
        task = asyncio.ensure_future(self._ack(int(params["sessionId"])))
        self._acks.add(task)
        task.add_done_callback(self._acks.discard)
        if self._pending is not None:
            self.dropped += 1
        self._pending = (str(params["data"]), received)
        self._ready.set()

    async def _ack(self, session_id: int) -> None:
        if self._cdp is None or self._stopped:
            return
        try:
            await self._cdp.send("Page.screencastFrameAck", {"sessionId": session_id})
        except Exception as exc:  # navigation or a closing page; Chromium resends on the next repaint
            log.debug("screencast.ack_failed", error=type(exc).__name__)

    async def _newest(self) -> AsyncIterator[tuple[str, float]]:
        """The newest pending frame each time one arrives: (base64 JPEG, time.time() received)."""
        while True:
            await self._ready.wait()
            self._ready.clear()
            if self._stopped:
                return
            pending, self._pending = self._pending, None
            if pending is not None:
                yield pending

    async def frames(self) -> AsyncIterator[ScreenFrame]:
        async for data, received in self._newest():
            try:
                frame = await asyncio.to_thread(decode_jpeg, base64.b64decode(data), received)
            except (OSError, ValueError, binascii.Error, Image.DecompressionBombError) as exc:
                self.undecodable += 1
                log.warning("screencast.undecodable_frame", error=type(exc).__name__)
                continue
            yield frame

    async def jpeg_frames(self) -> AsyncIterator[tuple[bytes, float]]:
        """The JPEG bytes as Chromium sent them, not decoded: for viewers that decode themselves."""
        async for data, received in self._newest():
            try:
                yield base64.b64decode(data, validate=True), received
            except binascii.Error as exc:
                self.undecodable += 1
                log.warning("screencast.undecodable_frame", error=type(exc).__name__)


class XvfbCapture:
    """ffmpeg `x11grab` of an Xvfb display as raw I420 (Chromium runs headed there, in kiosk mode).

    The Xvfb server itself is started by the container entrypoint (Phase 1); this class only captures it.
    """

    def __init__(self, display: str = ":99", width: int = 1280, height: int = 800, fps: int = 20) -> None:
        self.display, self.width, self.height, self.fps = display, width, height, fps
        self._proc: asyncio.subprocess.Process | None = None
        self._stopping = False

    @staticmethod
    def available(display: str = ":99") -> bool:
        """Linux, ffmpeg on PATH, and an X server listening on `display`."""
        if not sys.platform.startswith("linux") or shutil.which("ffmpeg") is None:
            return False
        number = display.lstrip(":").split(".")[0]
        return number.isdigit() and Path(f"/tmp/.X11-unix/X{number}").exists()  # noqa: S108 - X11 socket path

    def command(self) -> list[str]:
        return [
            "ffmpeg", "-loglevel", "error", "-f", "x11grab", "-draw_mouse", "0",
            "-video_size", f"{self.width}x{self.height}", "-framerate", str(self.fps), "-i", self.display,
            "-pix_fmt", "yuv420p", "-f", "rawvideo", "pipe:1",
        ]  # fmt: skip

    async def start(self) -> None:
        self._proc = await asyncio.create_subprocess_exec(*self.command(), stdout=asyncio.subprocess.PIPE)

    async def stop(self) -> None:
        self._stopping = True
        proc = self._proc
        if proc is None or proc.returncode is not None:
            return
        proc.terminate()
        try:
            await asyncio.wait_for(proc.wait(), timeout=STOP_TIMEOUT_S)
        except TimeoutError:
            log.warning("screencast.ffmpeg_kill")
            proc.kill()
            await proc.wait()

    async def frames(self) -> AsyncIterator[ScreenFrame]:
        if self._proc is None or self._proc.stdout is None:
            raise RuntimeError("XvfbCapture not started")
        async for frame in read_i420(self._proc.stdout, self.width, self.height):
            yield frame
        code = await self._proc.wait()
        if not self._stopping:
            raise RuntimeError(f"ffmpeg exited unexpectedly (code {code})")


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
    """Feeds a video source: newest frame first, capped at `fps`, last frame repeated after KEEPALIVE_S.

    `run` returns when the frame source ends, and raises (after logging) if the source fails, so a frozen
    track is never silent. A repeat re-sends the already converted frame.
    """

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
        last: tuple[ScreenFrame, rtc.VideoFrame] | None = None
        sent_at = 0.0
        try:
            while True:
                try:
                    await asyncio.wait_for(self._fresh.wait(), timeout=KEEPALIVE_S)
                except TimeoutError:
                    if reader.done():
                        break
                    if last is not None:
                        await self._send(*last, repeat=True)
                    continue
                await asyncio.sleep(max(0.0, sent_at + self._interval - time.monotonic()))
                self._fresh.clear()
                frame, self._latest = self._latest, None
                if frame is None:
                    if reader.done():
                        break
                    continue
                sent_at = time.monotonic()
                last = (frame, await asyncio.to_thread(frame.to_video_frame))
                await self._send(*last, repeat=False)
            await reader  # re-raises a source failure
        except asyncio.CancelledError:
            raise
        except Exception as exc:
            log.error("screencast.publisher_failed", error=type(exc).__name__)
            raise
        finally:
            if not reader.done():
                reader.cancel()
                with contextlib.suppress(asyncio.CancelledError):
                    await reader

    async def _read(self, frames: AsyncIterator[ScreenFrame]) -> None:
        try:
            async for frame in frames:
                self._latest = frame
                self._fresh.set()
        finally:
            self._fresh.set()  # wake run() so it notices the end
            aclose = getattr(frames, "aclose", None)
            if aclose is not None:
                await aclose()

    async def _send(self, frame: ScreenFrame, video: rtc.VideoFrame, *, repeat: bool) -> None:
        self._sink.capture_frame(video, timestamp_us=time.monotonic_ns() // 1000)
        if repeat:
            self.repeats += 1
        else:
            self.published += 1
        if self._on_published is not None:
            result = self._on_published(frame, time.time(), repeat)
            if result is not None:
                await result


@dataclass(frozen=True)
class ProductTrack:
    source: rtc.VideoSource
    track: rtc.LocalVideoTrack
    sid: str

    async def aclose(self, room: rtc.Room) -> None:
        with contextlib.suppress(Exception):  # the room may already be closed
            await room.local_participant.unpublish_track(self.sid)
        await self.source.aclose()


async def publish_product_track(room: rtc.Room, width: int, height: int, fps: int) -> ProductTrack:
    """Publish the `product` screen-share track (no simulcast, 2.5 Mbps). Feed `source` with ScreenPublisher.

    `width`/`height` are the viewport size; CDP frames match it because maxWidth/maxHeight equal the viewport.
    """
    source = rtc.VideoSource(width, height, is_screencast=True)
    track = rtc.LocalVideoTrack.create_video_track(TRACK_NAME, source)
    options = rtc.TrackPublishOptions(
        source=rtc.TrackSource.SOURCE_SCREENSHARE,
        simulcast=False,
        video_encoding=rtc.VideoEncoding(max_bitrate=MAX_BITRATE_BPS, max_framerate=float(fps)),
    )
    publication = await room.local_participant.publish_track(track, options)
    return ProductTrack(source, track, publication.sid)
