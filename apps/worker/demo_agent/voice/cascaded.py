"""Pipeline A: cascaded STT -> LLM -> TTS on LiveKit Agents (docs/build/04-worker.md section 10)."""

from __future__ import annotations

import asyncio
import contextlib
import time
from collections.abc import AsyncIterable, AsyncIterator, Callable
from dataclasses import dataclass, field
from typing import Any

import structlog
from livekit import rtc
from livekit.agents import Agent, AgentSession, FlushSentinel, ModelSettings, llm, vad
from livekit.agents.voice.events import UserInputTranscribedEvent, UserStateChangedEvent
from livekit.agents.voice.turn import TurnHandlingOptions

from demo_agent.i18n.languages import language_names
from demo_agent.voice.fillers import FillerCache
from demo_agent.voice.language import LanguageState, LanguageTracker
from demo_agent.voice.llm_bridge import ProviderLLM
from demo_agent.voice.stt.base import LocalSTT
from demo_agent.voice.tts.base import LocalTTS
from demo_agent.voice.turn_taking import TurnTaking

log = structlog.get_logger(__name__)

FRAME_MS = 20
FILLER_POLL_S = 0.05
MAX_EOS_LAG_S = 2.0
_END = object()
LANGUAGE_NAMES = language_names()  # the 26 supported languages (i18n/languages.py)


def pcm_frames(pcm16: bytes, sample_rate: int, frame_ms: int = FRAME_MS) -> list[rtc.AudioFrame]:
    """Split mono PCM16 into fixed-size frames (the last one zero-padded)."""
    samples = sample_rate * frame_ms // 1000
    step = samples * 2
    frames: list[rtc.AudioFrame] = []
    for start in range(0, len(pcm16), step):
        chunk = pcm16[start : start + step].ljust(step, b"\0")
        frames.append(rtc.AudioFrame(chunk, sample_rate, 1, samples))
    return frames


@dataclass
class TurnClock:
    """End-of-speech time of the latest buyer turn; consumed once by the filler logic."""

    clock: Callable[[], float] = time.monotonic
    eos_at: float | None = None

    def mark_eos(self, ago_s: float = 0.0) -> None:
        """`ago_s`: how long before now the buyer actually stopped (VAD reports silence after a delay)."""
        self.eos_at = self.clock() - min(max(ago_s, 0.0), MAX_EOS_LAG_S)

    def clear(self) -> None:
        self.eos_at = None

    def filler_due(self, filler_after_s: float) -> bool:
        return self.eos_at is not None and self.clock() >= self.eos_at + filler_after_s


@dataclass
class VoiceState:
    language: LanguageState
    tracker: LanguageTracker
    base_instructions: str = ""
    tasks: set[asyncio.Task[None]] = field(default_factory=set)
    on_filler: Callable[[float], None] | None = None  # called with the filler clip length in seconds
    pending_filler: str | None = None  # filler text emitted by llm_node, not yet played by tts_node
    fillers: FillerCache = field(default_factory=FillerCache)
    turn_clock: TurnClock = field(default_factory=TurnClock)


class DemoVoiceAgent(Agent):
    """Spoken replies with fillers; speech starts at the first sentence (non-streaming TTS adapter)."""

    def __init__(self, instructions: str, state: VoiceState, turn: TurnTaking, tts_engine: LocalTTS) -> None:
        super().__init__(instructions=instructions)
        self._state = state
        self._turn = turn
        self._tts_engine = tts_engine

    async def llm_node(
        self, chat_ctx: llm.ChatContext, tools: list[llm.Tool], model_settings: ModelSettings
    ) -> AsyncIterator[llm.ChatChunk | str | FlushSentinel]:
        """The filler lives here, not in tts_node: LiveKit starts TTS only once the first token arrives,
        and a slow first token is exactly when the buyer needs to hear something.

        The reply language is fixed per generation: the language line goes into this request's system message
        only, and the TTS voice is switched before any of this reply is spoken (ADR 0002 decision 7). It goes
        in the system message so the prompt prefix stays stable and the LLM server's prompt cache applies."""
        lang = self._state.language.current
        self._tts_engine.language = lang
        ctx = with_reply_language(chat_ctx, lang)
        source = Agent.default.llm_node(self, ctx, tools, model_settings)
        first: asyncio.Future[Any] = asyncio.ensure_future(anext(source.__aiter__(), _END))
        try:
            # A preemptive generation can start before the buyer has stopped, so the deadline is checked
            # until the first token arrives rather than computed once.
            clock = self._state.turn_clock
            while not first.done():
                if clock.filler_due(self._turn.filler_after_s):
                    clock.clear()
                    if (filler := self._take_filler()) is not None:
                        yield f"{filler} "  # trailing space: the transcript reads "Sure, Here is ..."
                        yield FlushSentinel()  # its own segment, so it plays now
                    break
                await asyncio.wait({first}, timeout=FILLER_POLL_S)
            item = await first
            while item is not _END:
                yield item
                item = await anext(source.__aiter__(), _END)
        finally:
            await _close_quietly(first, source)

    async def tts_node(
        self, text: AsyncIterable[str], model_settings: ModelSettings
    ) -> AsyncIterator[rtc.AudioFrame]:
        """A filler segment plays its pre-generated clip; everything else goes to the TTS engine."""
        chunks = text.__aiter__()
        pending, self._state.pending_filler = self._state.pending_filler, None
        head: list[str] = []
        if pending is not None:
            # The filler segment ends at its FlushSentinel, so reading it whole costs no latency.
            head = [chunk async for chunk in chunks]
            clip = self._filler_clip(pending, "".join(head))
            if clip is not None:
                for frame in pcm_frames(clip, self._tts_engine.sample_rate):
                    yield frame
                return

        async def rejoined() -> AsyncIterator[str]:
            for chunk in head:
                yield chunk
            async for chunk in chunks:
                yield chunk

        async for frame in Agent.default.tts_node(self, rejoined(), model_settings):
            yield frame

    def _take_filler(self) -> str | None:
        text = self._state.fillers.take_text(self._state.language.current)
        if text is None:
            return None
        self._state.pending_filler = text
        log.info("voice.filler", language=self._state.language.current)
        if self._state.on_filler is not None:
            clip = self._state.fillers.clip_for(self._tts_engine.language, text) or b""
            self._state.on_filler(len(clip) / 2 / self._tts_engine.sample_rate)
        return text

    def _filler_clip(self, pending: str, segment: str) -> bytes | None:
        if segment.strip() != pending:
            return None
        return self._state.fillers.clip_for(self._tts_engine.language, pending)


def turn_handling(
    turn: TurnTaking, turn_detection: object | None, preemptive: bool, stt_streaming: bool = True
) -> TurnHandlingOptions:
    """Section 10 settings. A non-streaming STT has no words until the buyer stops, so word-count gating
    would make barge-in impossible mid-sentence: then only the 0.5 s speech duration gates it (ADR 0002)."""
    options: TurnHandlingOptions = {
        "endpointing": {
            "mode": "fixed",
            "min_delay": turn.min_endpointing_delay_s,
            "max_delay": turn.max_endpointing_delay_s,
        },
        "interruption": {
            "enabled": turn.allow_interruptions,
            "mode": "vad",
            "min_duration": turn.min_interruption_duration_s,
            "min_words": turn.min_interruption_words if stt_streaming else 0,
        },
        "preemptive_generation": {"enabled": preemptive},
    }
    if turn_detection is not None:
        options["turn_detection"] = turn_detection  # type: ignore[typeddict-item]
    return options


def build_session(
    *,
    stt_engine: LocalSTT,
    llm_engine: ProviderLLM,
    tts_engine: LocalTTS,
    vad_model: vad.VAD,
    turn: TurnTaking,
    turn_detection: object | None,
    preemptive: bool = True,
    aec_warmup: bool = True,
) -> AgentSession[None]:
    """`aec_warmup`: LiveKit ignores barge-in for ~3 s after the agent first speaks (echo protection)."""
    extra: dict[str, Any] = {} if aec_warmup else {"aec_warmup_duration": None}
    return AgentSession(
        stt=stt_engine,
        vad=vad_model,
        llm=llm_engine,
        tts=tts_engine,
        turn_handling=turn_handling(turn, turn_detection, preemptive, stt_engine.capabilities.streaming),
        **extra,
    )


def wire_session(
    session: AgentSession[None],
    agent: DemoVoiceAgent,
    state: VoiceState,
    stt_engine: LocalSTT,
    tts_engine: LocalTTS,
) -> None:
    """Session events: end-of-speech clock for fillers, and language switching on final transcripts."""

    fixed_language_stt = (
        stt_engine.language is not None
    )  # Whisper auto-detects; Vosk has one model per language

    @session.on("user_state_changed")
    def _on_user_state(ev: UserStateChangedEvent) -> None:
        if ev.new_state == "speaking":
            state.turn_clock.clear()  # a stale end of speech must not trigger a filler later
        elif ev.old_state == "speaking":
            stopped = ev.speech_timestamp  # wall-clock end of speech, when LiveKit knows it
            state.turn_clock.mark_eos(time.time() - stopped if stopped else 0.0)
            state.fillers.picker.new_turn()

    @session.on("user_input_transcribed")
    def _on_transcript(ev: UserInputTranscribedEvent) -> None:
        if not ev.is_final or not ev.transcript.strip():
            return  # empty finals (noise) must not count towards a language switch
        update = state.tracker.observe(state.language, ev.language, ev.transcript)
        state.language = update.state
        if update.switched:
            lang = update.state.current
            if fixed_language_stt:
                stt_engine.set_language(lang)
            log.info("language.switched", language=lang)


def reply_language_line(lang: str) -> str:
    """The `reply_language` prompt variable."""
    return f"Reply language: {LANGUAGE_NAMES.get(lang, lang)}."


def with_language(instructions: str, lang: str) -> str:
    return f"{instructions}\n{reply_language_line(lang)}"


def with_reply_language(chat_ctx: llm.ChatContext, lang: str) -> llm.ChatContext:
    """A copy whose first system message ends with the reply-language line (the original is not changed)."""
    ctx = chat_ctx.copy()
    items = list(ctx.items)
    for i, item in enumerate(items):
        if isinstance(item, llm.ChatMessage) and item.role in ("system", "developer"):
            items[i] = item.model_copy(update={"content": [with_language(item.text_content or "", lang)]})
            break
    else:
        items.insert(0, llm.ChatMessage(role="system", content=[reply_language_line(lang)]))
    ctx.items = items
    return ctx


async def _close_quietly(first: asyncio.Future[Any], source: AsyncIterable[Any]) -> None:
    """Stop the upstream LLM stream (and its HTTP request) when the reply ends or is interrupted."""
    first.cancel()
    if first.done() and not first.cancelled():
        first.exception()  # retrieved, so asyncio does not warn about it
    aclose = getattr(source, "aclose", None)
    if aclose is not None:
        with contextlib.suppress(Exception):
            await aclose()
