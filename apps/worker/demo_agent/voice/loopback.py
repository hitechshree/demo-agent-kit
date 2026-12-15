"""In-process audio I/O for AgentSession: a paced microphone and a paced speaker, no room or network.

Used by the voice benchmark and by tests. The microphone plays queued speech in real time and silence
otherwise (VAD needs audio to see silence). The speaker "plays" frames in real time, records when every
20 ms of audio is heard, and stops immediately on `clear_buffer` (barge-in).
"""

from __future__ import annotations

import asyncio
import time
from collections import deque
from collections.abc import Callable
from dataclasses import dataclass, field
from typing import Any

import numpy as np
from livekit import rtc
from livekit.agents.inference_runner import _InferenceRunner
from livekit.agents.voice import io

FRAME_MS = 20
LOUD_RMS = 500.0  # PCM16 RMS above which a frame counts as speech (digital silence is 0)
SILENCE_GAP_S = 0.2
MAX_LAG_S = 0.1  # the paced microphone restarts its clock when the loop falls this far behind


def rms(pcm16: bytes | memoryview) -> float:
    samples = np.frombuffer(pcm16, dtype=np.int16).astype(np.float64)
    return float(np.sqrt(np.mean(samples**2))) if samples.size else 0.0


def split_frame(frame: rtc.AudioFrame, frame_ms: int = FRAME_MS) -> list[rtc.AudioFrame]:
    """TTS emits 200 ms frames; 20 ms frames give barge-in timing a finer resolution."""
    step = frame.sample_rate * frame_ms // 1000 * frame.num_channels
    data = np.frombuffer(frame.data, dtype=np.int16)
    out = []
    for start in range(0, len(data), step):
        chunk = data[start : start + step]
        out.append(
            rtc.AudioFrame(
                chunk.tobytes(), frame.sample_rate, frame.num_channels, len(chunk) // frame.num_channels
            )
        )
    return out


@dataclass
class SpeechTimeline:
    """Monotonic times at which loud frames started playing, with start/stop detection."""

    frame_s: float = FRAME_MS / 1000
    loud: list[float] = field(default_factory=list)

    def add(self, t: float, level: float) -> None:
        if level >= LOUD_RMS:
            self.loud.append(t)

    def first_after(self, t0: float) -> float | None:
        return next((t for t in self.loud if t > t0), None)

    def last(self) -> float | None:
        return self.loud[-1] if self.loud else None

    def stop_after(self, t0: float, now: float, gap: float = SILENCE_GAP_S) -> float | None:
        """End of the first loud run after `t0` that is followed by `gap` of silence."""
        after = [t for t in self.loud if t >= t0]
        for prev, nxt in zip(after, [*after[1:], None], strict=True):
            end = nxt if nxt is not None else now
            if end - prev >= gap:
                return prev + self.frame_s
        return None


class PacedMicrophone(io.AudioInput):
    """20 ms frames at real-time pace: queued speech first, otherwise digital silence."""

    def __init__(self, sample_rate: int) -> None:
        super().__init__(label="loopback-mic")
        self.sample_rate = sample_rate
        self._samples = sample_rate * FRAME_MS // 1000
        self._silence = bytes(self._samples * 2)
        self._pending: deque[tuple[bytes, asyncio.Future[tuple[float, float]]]] = deque()
        self._speech = b""
        self._done: asyncio.Future[tuple[float, float]] | None = None
        self._started = 0.0
        self._next_t: float | None = None

    def say(self, pcm16: bytes) -> asyncio.Future[tuple[float, float]]:
        """Queue speech; resolves to (first, last) monotonic times its frames were delivered."""
        fut: asyncio.Future[tuple[float, float]] = asyncio.get_running_loop().create_future()
        self._pending.append((pcm16, fut))
        return fut

    async def __anext__(self) -> rtc.AudioFrame:
        now = time.monotonic()
        # After an event-loop stall, restart pacing instead of bursting the missed frames.
        behind = self._next_t is not None and now - self._next_t > MAX_LAG_S
        self._next_t = now if self._next_t is None or behind else self._next_t + FRAME_MS / 1000
        if self._next_t > now:
            await asyncio.sleep(self._next_t - now)
        if not self._speech and self._done is None and self._pending:
            self._speech, self._done = self._pending.popleft()
            self._started = 0.0
        size = self._samples * 2
        if self._speech:
            chunk, self._speech = self._speech[:size].ljust(size, b"\0"), self._speech[size:]
            delivered = time.monotonic()
            self._started = self._started or delivered
            if not self._speech and self._done is not None:
                if not self._done.done():
                    self._done.set_result((self._started, delivered))
                self._done = None
        else:
            chunk = self._silence
        return rtc.AudioFrame(chunk, self.sample_rate, 1, self._samples)


class PacedSpeaker(io.AudioOutput):
    """Plays captured audio in real time into a `SpeechTimeline`; `clear_buffer` stops at once.

    `on_frame` receives each 20 ms frame at the moment it is played and `on_clear` fires on a barge-in, so a
    network listener can be fed at real-time pace (a remote buffer then never holds more than a few frames).
    """

    def __init__(
        self,
        sample_rate: int,
        timeline: SpeechTimeline,
        *,
        on_frame: Callable[[rtc.AudioFrame], None] | None = None,
        on_clear: Callable[[], None] | None = None,
    ) -> None:
        super().__init__(
            label="loopback-speaker",
            capabilities=io.AudioOutputCapabilities(pause=False),
            sample_rate=sample_rate,
        )
        self.timeline = timeline
        self._queue: deque[rtc.AudioFrame] = deque()
        self._open = False
        self._flushed = False
        self._started = False
        self._played = 0.0
        self._wake = asyncio.Event()
        self.cleared_at: list[float] = []  # when playback was cut (barge-in)
        self._on_frame = on_frame
        self._on_clear = on_clear
        self._task = asyncio.ensure_future(self._play())

    async def capture_frame(self, frame: rtc.AudioFrame) -> None:
        await super().capture_frame(frame)
        if not self._open:
            self._open, self._flushed, self._started, self._played = True, False, False, 0.0
        self._queue.extend(split_frame(frame))
        self._wake.set()

    def flush(self) -> None:
        super().flush()
        if self._open:
            self._flushed = True
            self._wake.set()

    def clear_buffer(self) -> None:
        self._queue.clear()
        if self._open:
            self.cleared_at.append(time.monotonic())
            if self._on_clear is not None:
                self._on_clear()
            self._finish(interrupted=True)

    def _finish(self, *, interrupted: bool) -> None:
        self._open = self._flushed = False
        self.on_playback_finished(playback_position=self._played, interrupted=interrupted)

    async def _play(self) -> None:
        next_t = time.monotonic()
        while True:
            if not self._queue:
                if self._open and self._flushed:
                    self._finish(interrupted=False)
                self._wake.clear()
                await self._wake.wait()
                next_t = time.monotonic()
                continue
            frame = self._queue.popleft()
            if not self._started:
                self._started = True
                self.on_playback_started(created_at=time.time())
            self.timeline.add(time.monotonic(), rms(frame.data))
            if self._on_frame is not None:
                self._on_frame(frame)
            self._played += frame.duration
            next_t += frame.duration
            await asyncio.sleep(max(0.0, next_t - time.monotonic()))

    async def aclose(self) -> None:
        self._task.cancel()


class InProcessInference:
    """`InferenceExecutor` that runs registered LiveKit inference runners (the turn detector) in threads.

    A LiveKit job normally gets a separate inference process; outside a job this keeps the same model.
    """

    def __init__(self) -> None:
        self._runners: dict[str, Any] = {}
        self._lock = asyncio.Lock()

    async def warm(self) -> tuple[str, ...]:
        """Load every registered model now; a first request would otherwise hit the caller's timeout."""
        for method in _InferenceRunner.registered_runners:
            await self._runner(method)
        return tuple(self._runners)

    async def _runner(self, method: str) -> Any:
        async with self._lock:
            runner = self._runners.get(method)
            if runner is None:
                runner = _InferenceRunner.registered_runners[method]()
                await asyncio.to_thread(runner.initialize)
                self._runners[method] = runner
            return runner

    async def do_inference(self, method: str, data: bytes) -> bytes | None:
        runner = await self._runner(method)
        result: bytes | None = await asyncio.to_thread(runner.run, data)
        return result


def local_turn_detector(executor: InProcessInference) -> Any:
    """LiveKit's multilingual turn-detector model, fed by an in-process executor."""
    from livekit.plugins.turn_detector.base import EOUModelBase
    from livekit.plugins.turn_detector.multilingual import MultilingualModel

    model = MultilingualModel.__new__(MultilingualModel)
    EOUModelBase.__init__(model, model_type="multilingual", inference_executor=executor)
    return model
