"""Production voice I/O on LiveKit Agents (ADR 0002 pipeline A, 04-worker.md section 10, ADR 0030).

`AgentSession` keeps doing what it is good at: Silero VAD, the turn detector and the endpointing delays,
streaming STT, interruption gating (0.5 s and 1 word; 2 in meetings) and audio playout. The reply does NOT
come from LiveKit's LLM node: at the end of each buyer turn `on_user_turn_completed` hands the transcript to
the live conversation (our `AgentLoop`, with tools) and raises `StopResponse`. The conversation speaks
through `say()`, sentence by sentence, so speech still starts at the first sentence.

Barge-in: LiveKit interrupts the playing utterance when the buyer talks over it; the done-callback reports
it once (`on_barge_in`), and the conversation stops every queued utterance of the turn. Utterances stopped by
the conversation itself are not reported as barge-in.
"""

from __future__ import annotations

import time
from collections.abc import AsyncIterable, AsyncIterator
from typing import Any, Protocol

import structlog
from livekit import rtc
from livekit.agents import Agent, AgentSession, ModelSettings, llm, tts, vad
from livekit.agents.llm import StopResponse
from livekit.agents.voice.events import ErrorEvent, UserInputTranscribedEvent, UserStateChangedEvent
from livekit.agents.voice.speech_handle import SpeechHandle

from demo_agent.telemetry.metrics import WorkerMetrics
from demo_agent.voice.cascaded import pcm_frames, turn_handling
from demo_agent.voice.stt.base import LocalSTT
from demo_agent.voice.tts.base import LocalTTS
from demo_agent.voice.turn_taking import TurnTaking

log = structlog.get_logger(__name__)

AGENT_INSTRUCTIONS = "Replies come from the demo agent loop, not from this session's LLM."
MAX_EOS_LAG_S = 2.0


class VoiceListener(Protocol):
    """`session.conversation.Conversation` as the voice side calls it."""

    def on_user_speaking(self) -> None: ...

    def on_user_silent(self, eos_ns: int | None = None) -> None: ...

    def on_transcript(self, text: str, language: str | None, final: bool) -> None: ...

    def on_user_turn(self, text: str, language: str | None = None) -> None: ...

    def on_audio_started(self, filler: bool) -> None: ...

    def on_barge_in(self) -> None: ...

    def on_tts_error(self) -> None: ...


class HandlePlayback:
    """`conversation.Playback` over a LiveKit `SpeechHandle`."""

    def __init__(self, handle: SpeechHandle) -> None:
        self.handle = handle

    @property
    def interrupted(self) -> bool:
        return self.handle.interrupted

    def done(self) -> bool:
        return self.handle.done()

    async def wait(self) -> None:
        await self.handle.wait_for_playout()


class DemoTurnAgent(Agent):
    """Hands each finished buyer turn to the conversation; times the TTS for `tts_first_audio_ms`."""

    def __init__(self, voice: LiveKitVoice) -> None:
        super().__init__(instructions=AGENT_INSTRUCTIONS)
        self._voice = voice

    async def on_user_turn_completed(self, turn_ctx: llm.ChatContext, new_message: llm.ChatMessage) -> None:
        self._voice.user_turn(new_message.text_content or "")
        raise StopResponse()

    async def tts_node(
        self, text: AsyncIterable[str], model_settings: ModelSettings
    ) -> AsyncIterator[rtc.AudioFrame]:
        started = time.monotonic_ns()
        first = True
        async for frame in Agent.default.tts_node(self, text, model_settings):
            if first:
                first = False
                self._voice.first_audio((time.monotonic_ns() - started) / 1e6, filler=False)
            yield frame


class LiveKitVoice:
    """`conversation.VoiceOutput` plus the session event wiring to a `VoiceListener`."""

    def __init__(
        self,
        *,
        stt_engine: LocalSTT,
        tts_engine: LocalTTS,
        vad_model: vad.VAD,
        turn: TurnTaking,
        turn_detection: object | None,
        listener: VoiceListener,
        metrics: WorkerMetrics | None = None,
        aec_warmup: bool = True,
        room: rtc.Room | None = None,
    ) -> None:
        self._room = room
        self._stt = stt_engine
        self._tts = tts_engine
        self._listener = listener
        self._metrics = metrics
        self._handles: list[SpeechHandle] = []
        self._stopped: set[str] = set()
        extra: dict[str, Any] = {} if aec_warmup else {"aec_warmup_duration": None}
        self.session: AgentSession[None] = AgentSession(
            stt=stt_engine,
            vad=vad_model,
            tts=tts_engine,
            turn_handling=turn_handling(
                turn, turn_detection, preemptive=False, stt_streaming=stt_engine.capabilities.streaming
            ),
            **extra,
        )
        self.agent = DemoTurnAgent(self)
        self._wire()

    @property
    def provider(self) -> str:
        return self._tts.model

    @property
    def stt_provider(self) -> str:
        return self._stt.model

    # ---------------------------------------------------------------- output

    def say(self, text: str, clip: bytes | None = None) -> HandlePlayback:
        if clip is None:
            handle = self.session.say(text, allow_interruptions=True, add_to_chat_ctx=False)
        else:
            handle = self.session.say(
                text, audio=self._clip_frames(clip), allow_interruptions=True, add_to_chat_ctx=False
            )
        self._handles = [h for h in self._handles if not h.done()]
        self._handles.append(handle)
        handle.add_done_callback(self._on_done)
        return HandlePlayback(handle)

    def stop(self) -> None:
        for handle in self._handles:
            if not handle.done():
                self._stopped.add(handle.id)
                handle.interrupt(force=True)
        self._handles = []

    def set_language(self, language: str) -> None:
        self._tts.language = language
        if self._stt.language is not None:  # per-language engine (Vosk); Whisper keeps auto-detecting
            self._stt.set_language(language)

    async def synthesize(self, text: str, language: str) -> bytes:
        return await self._tts.synthesize_pcm(text, language)

    async def _clip_frames(self, clip: bytes) -> AsyncIterator[rtc.AudioFrame]:
        for i, frame in enumerate(pcm_frames(clip, self._tts.sample_rate)):
            if i == 0:
                self.first_audio(0.0, filler=True)
            yield frame

    def first_audio(self, tts_ms: float, *, filler: bool) -> None:
        if not filler and self._metrics is not None:
            self._metrics.tts_first_audio(self.provider, tts_ms)
        self._listener.on_audio_started(filler)

    def _on_done(self, handle: SpeechHandle) -> None:
        if handle.id in self._stopped:
            self._stopped.discard(handle.id)
            return
        if handle.interrupted:
            self._listener.on_barge_in()

    def user_turn(self, text: str) -> None:
        if text.strip():
            self._listener.on_user_turn(text)

    # ---------------------------------------------------------------- input

    def _wire(self) -> None:
        listener = self._listener

        @self.session.on("user_state_changed")
        def _on_user_state(ev: UserStateChangedEvent) -> None:
            if ev.new_state == "speaking":
                listener.on_user_speaking()
            elif ev.old_state == "speaking":
                listener.on_user_silent(eos_ns(ev.speech_timestamp))

        @self.session.on("user_input_transcribed")
        def _on_transcript(ev: UserInputTranscribedEvent) -> None:
            listener.on_transcript(ev.transcript, str(ev.language) if ev.language else None, ev.is_final)

        @self.session.on("error")
        def _on_error(ev: ErrorEvent) -> None:
            if isinstance(ev.source, tts.TTS):
                log.warning("voice.tts_error", recoverable=getattr(ev.error, "recoverable", None))
                listener.on_tts_error()

    async def start(self) -> None:
        """Join the room's audio (our own captions/chat topics replace LiveKit's text I/O). Without a room
        the caller has set `session.input.audio` / `session.output.audio` (tests, benchmarks)."""
        room = self._room
        if room is None:
            await self.session.start(agent=self.agent, record=False)
            return
        from livekit.agents.voice.room_io import RoomOptions

        await self.session.start(
            agent=self.agent,
            room=room,
            room_options=RoomOptions(text_input=False, text_output=False),
            record=False,
        )

    async def aclose(self) -> None:
        await self.session.aclose()


def eos_ns(speech_timestamp: float | None, now_wall: float | None = None, now_ns: int | None = None) -> int:
    """LiveKit reports the end of speech in wall-clock seconds; convert to `time.monotonic_ns()`."""
    mono = time.monotonic_ns() if now_ns is None else now_ns
    if not speech_timestamp:
        return mono
    wall = time.time() if now_wall is None else now_wall
    lag = min(max(wall - speech_timestamp, 0.0), MAX_EOS_LAG_S)
    return mono - int(lag * 1e9)
