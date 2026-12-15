"""Microphone input fed by a network stream (task 0.10: the demo test page sends PCM over a WebSocket).

The session reads 20 ms frames at real-time pace: buffered buyer audio first, digital silence otherwise (VAD
needs audio to see silence). Audio that arrives faster than real time (a whole clip at once) is played at
real-time pace from the buffer; past `max_buffer_s` the oldest audio is dropped so latency stays bounded.
"""

from __future__ import annotations

import asyncio
import time

from livekit import rtc
from livekit.agents.voice import io

from demo_agent.voice.loopback import FRAME_MS, MAX_LAG_S

DEFAULT_MAX_BUFFER_S = 30.0


class StreamMicrophone(io.AudioInput):
    def __init__(self, sample_rate: int, max_buffer_s: float = DEFAULT_MAX_BUFFER_S) -> None:
        super().__init__(label="stream-mic")
        self.sample_rate = sample_rate
        self._samples = sample_rate * FRAME_MS // 1000
        self._frame_bytes = self._samples * 2
        self._silence = bytes(self._frame_bytes)
        self._max_bytes = int(max_buffer_s * sample_rate) * 2
        self._buffer = bytearray()
        self._next_t: float | None = None
        self.dropped_bytes = 0
        self._partial = b""

    def feed(self, pcm16: bytes) -> None:
        """Mono 16-bit little-endian PCM at `sample_rate`; an odd trailing byte waits for the next feed."""
        data = self._partial + pcm16
        cut = len(data) - len(data) % 2
        self._partial = data[cut:]
        self._buffer += data[:cut]
        excess = len(self._buffer) - self._max_bytes
        if excess > 0:
            excess += excess % 2
            del self._buffer[:excess]
            self.dropped_bytes += excess

    @property
    def buffered_s(self) -> float:
        return len(self._buffer) / 2 / self.sample_rate

    async def __anext__(self) -> rtc.AudioFrame:
        now = time.monotonic()
        behind = self._next_t is not None and now - self._next_t > MAX_LAG_S
        self._next_t = now if self._next_t is None or behind else self._next_t + FRAME_MS / 1000
        if self._next_t > now:
            await asyncio.sleep(self._next_t - now)
        if self._buffer:
            chunk = bytes(self._buffer[: self._frame_bytes]).ljust(self._frame_bytes, b"\0")
            del self._buffer[: self._frame_bytes]
        else:
            chunk = self._silence
        return rtc.AudioFrame(chunk, self.sample_rate, 1, self._samples)
