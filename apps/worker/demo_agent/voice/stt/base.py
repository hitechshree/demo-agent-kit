"""STT engine interface and the LiveKit adapter.

Engines are plain synchronous objects (CPU-bound); the adapter runs them in a worker thread so the event
loop never blocks (CLAUDE.md section 6). Input is resampled to 16 kHz mono PCM16.
"""

from __future__ import annotations

import asyncio
import time
from dataclasses import dataclass
from typing import Literal, Protocol, runtime_checkable

import numpy as np
import structlog
from livekit import rtc
from livekit.agents import APIConnectOptions, stt, utils
from livekit.agents.language import LanguageCode
from livekit.agents.types import DEFAULT_API_CONNECT_OPTIONS, NOT_GIVEN, NotGivenOr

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


class SttStream(Protocol):
    """Incremental recognition of one audio stream (16 kHz mono PCM16), fed from one thread at a time."""

    def accept(self, pcm16: bytes) -> str:
        """Feed audio; returns the text recognized so far in the current utterance (may be empty)."""
        ...

    def finish(self) -> Transcript:
        """End the current utterance: its final text, then start a new utterance."""
        ...


@runtime_checkable
class StreamingSttEngine(Protocol):
    name: str

    def transcribe(self, pcm16: bytes, language: str | None) -> Transcript: ...

    def open_stream(self, language: str | None) -> SttStream: ...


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
    """Engines with `open_stream` stream (interim words while the buyer talks, final text right after); others
    are non-streaming and AgentSession wraps them with VAD segmentation (one final transcript per segment)."""

    def __init__(self, engine: SttEngine, language: str | None = None) -> None:
        streaming = isinstance(engine, StreamingSttEngine)
        super().__init__(capabilities=stt.STTCapabilities(streaming=streaming, interim_results=streaming))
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

    def stream(
        self,
        *,
        language: NotGivenOr[str] = NOT_GIVEN,
        conn_options: APIConnectOptions = DEFAULT_API_CONNECT_OPTIONS,
    ) -> stt.RecognizeStream:
        if not isinstance(self._engine, StreamingSttEngine):
            return super().stream(language=language, conn_options=conn_options)
        return LocalRecognizeStream(self, self._engine, conn_options=conn_options)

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


FEED_BYTES = STT_SAMPLE_RATE * 2 // 10  # hand audio to the engine thread every 100 ms
STABLE_S = 0.35  # utterance ends when its text has not changed for this much audio


class LocalRecognizeStream(stt.RecognizeStream):
    """Streaming recognition for engines with `open_stream`.

    An utterance ends (FINAL_TRANSCRIPT) when its text has not changed for STABLE_S of audio, or when LiveKit
    flushes the stream. Text stability is independent of microphone level, unlike an energy threshold.
    """

    def __init__(
        self, owner: LocalSTT, engine: StreamingSttEngine, *, conn_options: APIConnectOptions
    ) -> None:
        super().__init__(stt=owner, conn_options=conn_options, sample_rate=STT_SAMPLE_RATE)
        self._owner = owner
        self._engine = engine
        self._utterance = 0
        self._text = ""
        self._stable_s = 0.0

    async def _run(self) -> None:
        language = self._owner.language
        session = await asyncio.to_thread(self._engine.open_stream, language)
        pending = bytearray()
        async for item in self._input_ch:
            if isinstance(item, stt.RecognizeStream._FlushSentinel):
                await self._feed(session, bytes(pending))
                pending.clear()
                await self._finish(session)
                continue
            if not self._text and self._owner.language != language:
                # Mid-session language switch: a per-language engine (Vosk) gets the new model at the
                # next utterance boundary, never in the middle of one.
                language = self._owner.language
                session = await asyncio.to_thread(self._engine.open_stream, language)
                log.info("stt.language_switched", engine=self._engine.name, language=language)
            pending += to_pcm16_16k(item)
            if len(pending) >= FEED_BYTES:
                await self._feed(session, bytes(pending))
                pending.clear()
                if self._text and self._stable_s >= STABLE_S:
                    await self._finish(session)
        await self._finish(session)

    async def _feed(self, session: SttStream, pcm: bytes) -> None:
        if not pcm:
            return
        text = await asyncio.to_thread(session.accept, pcm)
        if text == self._text:
            self._stable_s += len(pcm) / 2 / STT_SAMPLE_RATE
            return
        if not self._text:
            self._emit(stt.SpeechEventType.START_OF_SPEECH, "")
        self._text, self._stable_s = text, 0.0
        self._emit(stt.SpeechEventType.INTERIM_TRANSCRIPT, text)

    async def _finish(self, session: SttStream) -> None:
        if not self._text:
            return
        started = time.monotonic_ns()
        result = await asyncio.to_thread(session.finish)
        log.info(
            "stt.final",
            engine=self._engine.name,
            ms=(time.monotonic_ns() - started) // 1_000_000,
            language=result.language,
            words=len(result.text.split()),
            streaming=True,
        )  # never the text itself
        self._text, self._stable_s = "", 0.0
        if result.text:
            self._emit(stt.SpeechEventType.FINAL_TRANSCRIPT, result.text, result.language)
        self._emit(stt.SpeechEventType.END_OF_SPEECH, "")
        self._utterance += 1

    def _emit(self, kind: stt.SpeechEventType, text: str, language: str | None = None) -> None:
        lang = LanguageCode(language or self._owner.language or "en")
        self._event_ch.send_nowait(
            stt.SpeechEvent(
                type=kind,
                request_id=f"{self._engine.name}-{self._utterance}",
                alternatives=[stt.SpeechData(language=lang, text=text)] if text else [],
            )
        )
