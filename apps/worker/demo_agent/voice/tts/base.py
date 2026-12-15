"""TTS engine interface and the LiveKit adapter.

Engines synthesize one text segment to PCM16 mono. AgentSession wraps the non-streaming adapter with a
sentence tokenizer, so speech starts after the first sentence instead of the whole reply.
"""

from __future__ import annotations

import asyncio
import time
from dataclasses import dataclass
from typing import Literal, Protocol

import structlog
from livekit.agents import APIConnectOptions, tts
from livekit.agents.types import DEFAULT_API_CONNECT_OPTIONS
from livekit.agents.utils import shortuuid

log = structlog.get_logger(__name__)


@dataclass(frozen=True)
class Speech:
    pcm16: bytes  # mono, little-endian
    sample_rate: int


class TtsEngine(Protocol):
    name: str
    sample_rate: int

    def synthesize(self, text: str, language: str) -> Speech: ...


class LocalTTS(tts.TTS[Literal["metrics_collected", "error"]]):
    def __init__(self, engine: TtsEngine, language: str = "en") -> None:
        super().__init__(
            capabilities=tts.TTSCapabilities(streaming=False), sample_rate=engine.sample_rate, num_channels=1
        )
        self._engine = engine
        self.language = language

    @property
    def model(self) -> str:
        return self._engine.name

    @property
    def provider(self) -> str:
        return "local"

    async def synthesize_pcm(self, text: str, language: str | None = None) -> bytes:
        """Whole clip, used to pre-generate fillers."""
        speech = await asyncio.to_thread(self._engine.synthesize, text, language or self.language)
        return speech.pcm16

    def synthesize(
        self, text: str, *, conn_options: APIConnectOptions = DEFAULT_API_CONNECT_OPTIONS
    ) -> tts.ChunkedStream:
        return _LocalChunkedStream(tts=self, input_text=text, conn_options=conn_options)


class _LocalChunkedStream(tts.ChunkedStream):
    def __init__(self, *, tts: LocalTTS, input_text: str, conn_options: APIConnectOptions) -> None:
        super().__init__(tts=tts, input_text=input_text, conn_options=conn_options)
        self._local = tts

    async def _run(self, output_emitter: tts.AudioEmitter) -> None:
        engine = self._local._engine
        output_emitter.initialize(
            request_id=shortuuid(), sample_rate=engine.sample_rate, num_channels=1, mime_type="audio/pcm"
        )
        started = time.monotonic_ns()
        speech = await asyncio.to_thread(engine.synthesize, self._input_text, self._local.language)
        log.info("tts.segment", engine=engine.name, ms=(time.monotonic_ns() - started) // 1_000_000,
                 chars=len(self._input_text))  # fmt: skip
        output_emitter.push(speech.pcm16)
        output_emitter.flush()
