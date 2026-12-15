"""STT engine interface and the LiveKit adapter.

Engines are plain synchronous objects (CPU-bound); the adapter runs them in a worker thread so the event
loop never blocks (CLAUDE.md section 6). Input is resampled to 16 kHz mono PCM16.
"""

from __future__ import annotations

import asyncio
import time
from dataclasses import dataclass
from typing import Literal, Protocol

import numpy as np
import structlog
from livekit import rtc
from livekit.agents import APIConnectOptions, stt, utils
from livekit.agents.language import LanguageCode
from livekit.agents.types import NOT_GIVEN, NotGivenOr

log = structlog.get_logger(__name__)
STT_SAMPLE_RATE = 16_000


@dataclass(frozen=True)
class Transcript:
    text: str
    language: str  # base tag such as `en`, `hi`
    duration_ms: int = 0


class SttEngine(Protocol):
    name: str

    def transcribe(self, pcm16: bytes, language: str | None) -> Transcript:
        """`pcm16`: 16 kHz mono little-endian. `language=None` means auto-detect when supported."""
        ...


def to_pcm16_16k(frames: utils.AudioBuffer) -> bytes:
    frame = utils.combine_frames(frames) if isinstance(frames, list) else frames
    if frame.num_channels > 1:
        samples = np.frombuffer(frame.data, dtype=np.int16).reshape(-1, frame.num_channels)
        mono = samples.mean(axis=1).astype(np.int16)
        frame = rtc.AudioFrame(mono.tobytes(), frame.sample_rate, 1, len(mono))
    if frame.sample_rate == STT_SAMPLE_RATE:
        return bytes(frame.data)
    resampler = rtc.AudioResampler(frame.sample_rate, STT_SAMPLE_RATE, num_channels=1)
    out = [*resampler.push(frame), *resampler.flush()]
    return b"".join(bytes(f.data) for f in out)


class LocalSTT(stt.STT[Literal["metrics_collected", "error"]]):
    """Non-streaming STT: AgentSession wraps it with VAD segmentation (one final transcript per segment)."""

    def __init__(self, engine: SttEngine, language: str | None = None) -> None:
        super().__init__(capabilities=stt.STTCapabilities(streaming=False, interim_results=False))
        self._engine = engine
        self._language = language

    @property
    def model(self) -> str:
        return self._engine.name

    @property
    def provider(self) -> str:
        return "local"

    @property
    def language(self) -> str | None:
        """None: the engine detects the language itself."""
        return self._language

    def set_language(self, language: str | None) -> None:
        self._language = language

    async def _recognize_impl(
        self,
        buffer: utils.AudioBuffer,
        *,
        language: NotGivenOr[str] = NOT_GIVEN,
        conn_options: APIConnectOptions,
    ) -> stt.SpeechEvent:
        pcm = to_pcm16_16k(buffer)
        wanted = language if isinstance(language, str) else self._language
        started = time.monotonic_ns()
        result = await asyncio.to_thread(self._engine.transcribe, pcm, wanted)
        log.info(
            "stt.final",
            engine=self._engine.name,
            ms=(time.monotonic_ns() - started) // 1_000_000,
            language=result.language,
            words=len(result.text.split()),
        )  # never the text itself: it can contain personal data
        return stt.SpeechEvent(
            type=stt.SpeechEventType.FINAL_TRANSCRIPT,
            request_id=f"{self._engine.name}-{started}",
            alternatives=[
                stt.SpeechData(language=LanguageCode(result.language or wanted or "en"), text=result.text)
            ],
            recognition_usage=stt.RecognitionUsage(audio_duration=len(pcm) / 2 / STT_SAMPLE_RATE),
        )
