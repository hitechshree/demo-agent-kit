"""The live conversation of one session (04-worker.md sections 9-11, task 1.7, ADR 0030).

Voice and text chat go through the same `AgentLoop.handle_turn`:
- a voice turn comes from the voice pipeline (end of turn after STT), a chat message from the `chat`
  data topic;
- every sentence the loop speaks is captioned (`captions` topic) and queued on the TTS (unless audio is
  muted);
  a typed turn's whole reply is also sent back on `chat`;
- a new turn, or the buyer talking over the agent (barge-in), stops the agent's speech at once, cancels the
  in-flight turn (a browser action already running finishes, see `Brain.execute`) and records
  `utterance.interrupted`; history keeps only what the buyer heard;
- a filler plays if no audio has started 900 ms after the buyer stopped talking (one per turn, pre-generated
  per session language at session start);
- the reply language follows the buyer (2 utterances, or 1 of >= 6 words, or the widget's language picker):
  STT language, TTS voice, prompt `reply_language` and fixed lines switch together;
- per turn: spans, `llm_first_token_ms`, usage, `utterance.final` for both sides and `turn.latency`.

Everything here is pure asyncio over small protocols, so it is tested with fakes; the LiveKit adapters are in
`voice/livekit_voice.py` and `session/live.py`.
"""

from __future__ import annotations

import asyncio
import contextlib
import json
import time
from collections.abc import Callable, Coroutine, Sequence
from dataclasses import dataclass, field
from typing import Any, Protocol

import structlog

from demo_agent.agent.lines import Lines, lines_for, localize
from demo_agent.agent.loop import LlmCall
from demo_agent.contracts.models import EndReason, EventActor
from demo_agent.session.agent_events import SessionEventSink, turn_ref
from demo_agent.session.costs import UsageMeter
from demo_agent.session.recovery import AbuseAction, AbuseTracker, IdleTracker, TtsHealth
from demo_agent.telemetry.metrics import WorkerMetrics
from demo_agent.telemetry.turn_timing import TurnSpans, TurnTimeline
from demo_agent.tools.base import SessionControl
from demo_agent.voice.fillers import FillerCache
from demo_agent.voice.language import LanguageState, LanguageTracker, base_language, detect_text_language

log = structlog.get_logger(__name__)

MAX_CHAT_CHARS = 2000
MAX_CAPTION_CHARS = 500
PLAYOUT_TIMEOUT_S = 120.0  # a turn never waits longer than this for its audio to finish
LINE_PLAYOUT_TIMEOUT_S = 10.0
NS_PER_S = 1_000_000_000
END_REASONS = {
    "buyer_done": EndReason.buyer_done,
    "booked": EndReason.booked,
    "abuse": EndReason.abuse,
    "off_topic": EndReason.abuse,  # 04-worker.md section 14: repeated off-topic attempts end as abuse
    "timeout": EndReason.idle,
    "error": EndReason.worker_error,
}
ABUSE_REASONS = frozenset({"abuse", "off_topic"})
MEETING_CHANNEL = "meeting"


class Playback(Protocol):
    """One queued utterance of the agent."""

    @property
    def interrupted(self) -> bool: ...

    def done(self) -> bool: ...

    async def wait(self) -> None: ...


class VoiceOutput(Protocol):
    """The TTS side of the voice pipeline."""

    @property
    def provider(self) -> str: ...

    def say(self, text: str, clip: bytes | None = None) -> Playback:
        """Queue `text` (or the pre-generated `clip` for it); returns at once."""
        ...

    def stop(self) -> None:
        """Stop the playing utterance and drop the queued ones now."""
        ...

    def set_language(self, language: str) -> None:
        """STT language (per-language engines) and TTS voice."""
        ...

    async def synthesize(self, text: str, language: str) -> bytes: ...


class DataLink(Protocol):
    async def publish(self, topic: str, payload: bytes) -> None: ...


class TurnBrain(Protocol):
    """`session.brain.Brain` as the conversation uses it."""

    control: SessionControl

    async def handle_turn(self, utterance: str) -> object: ...

    def reply_interrupted(self, heard: str) -> None: ...

    def set_language(self, language: str) -> None: ...

    async def settle(self) -> None: ...


@dataclass
class _Turn:
    timeline: TurnTimeline
    text: str
    language: str
    spoken: list[tuple[str, Playback | None]] = field(default_factory=list)
    filler: Playback | None = None
    cut: bool = False
    finished: bool = False
    task: asyncio.Task[None] | None = None
    captions: int = 0

    @property
    def voice(self) -> bool:
        return self.timeline.voice

    def heard(self) -> str:
        """Sentences the buyer heard in full (captions-only sentences count as heard)."""
        return " ".join(
            text for text, pb in self.spoken if pb is None or (pb.done() and not pb.interrupted)
        ).strip()

    def full(self) -> str:
        return " ".join(text for text, _ in self.spoken).strip()


@dataclass(frozen=True)
class ConversationConfig:
    channel: str = "widget"
    languages: tuple[str, ...] = ("en",)
    default_language: str = "en"
    filler_after_s: float = 0.9


@dataclass
class _Voice:
    """Buyer speech marks between turns."""

    speech_start_ns: int | None = None
    eos_ns: int | None = None
    stt_final_ns: int | None = None
    language: str | None = None
    utterance: int = 0


class Conversation:
    def __init__(
        self,
        config: ConversationConfig,
        *,
        data: DataLink,
        events: SessionEventSink,
        voice: VoiceOutput | None = None,
        usage: UsageMeter | None = None,
        metrics: WorkerMetrics | None = None,
        spans: TurnSpans | None = None,
        idle: IdleTracker | None = None,
        tts_health: TtsHealth | None = None,
        request_end: Callable[[EndReason], None] | None = None,
        clock_ns: Callable[[], int] = time.monotonic_ns,
    ) -> None:
        self._cfg = config
        self._data = data
        self._events = events
        self._voice = voice
        self._usage = usage or UsageMeter()
        self._metrics = metrics
        self._spans = spans or TurnSpans()
        self._idle = idle
        self._tts = tts_health or TtsHealth()
        self._abuse = AbuseTracker()
        self._request_end = request_end
        self._now = clock_ns
        self._brain: TurnBrain | None = None
        self._tracker = LanguageTracker(config.languages, config.default_language)
        self._lang: LanguageState = self._tracker.initial()
        self._fillers: FillerCache | None = None
        self._turn: _Turn | None = None
        self._turns = 0
        self._marks = _Voice()
        self._lock = asyncio.Lock()
        self._tasks: set[asyncio.Task[Any]] = set()
        self._lines_said = 0
        self._last_typed = False
        self.muted = False
        self.closing_said = False
        self.closed = False

    # ------------------------------------------------------------------ wiring

    def attach(self, brain: TurnBrain) -> None:
        self._brain = brain

    def attach_voice(self, voice: VoiceOutput) -> None:
        """The voice pipeline starts after the brain (it needs this conversation as its listener)."""
        self._voice = voice
        voice.set_language(self.language)

    @property
    def language(self) -> str:
        return self._lang.current

    def lines(self) -> Lines:
        return lines_for(self.language)

    def heard(self) -> str:
        """`AgentServices.heard`: what the buyer heard of the current turn (the cut text for history)."""
        return self._turn.heard() if self._turn is not None else ""

    def start(self) -> None:
        """Pre-generate the fillers for every session language in the background (no filler until ready)."""
        if self._voice is not None:
            self._spawn(self._build_fillers(self._voice))

    async def _build_fillers(self, voice: VoiceOutput) -> None:
        try:
            self._fillers = await FillerCache.build(self._cfg.languages, voice.synthesize)
            log.info("voice.fillers_ready", languages=list(self._fillers.audio))
        except Exception as exc:  # fillers only hide latency; the session goes on without them
            log.warning("voice.fillers_failed", reason=type(exc).__name__)

    def _spawn(self, work: Coroutine[Any, Any, Any]) -> None:
        task = asyncio.ensure_future(work)
        self._tasks.add(task)
        task.add_done_callback(self._tasks.discard)

    # -------------------------------------------------------------- voice input

    def on_user_speaking(self) -> None:
        self._marks.speech_start_ns = self._now()
        self._marks.eos_ns = None
        if self._idle is not None:
            self._idle.activity()

    def on_user_silent(self, eos_ns: int | None = None) -> None:
        eos = eos_ns if eos_ns is not None else self._now()
        self._marks.eos_ns = eos
        if self._marks.speech_start_ns is not None and self._voice is not None:
            seconds = max(0.0, (eos - self._marks.speech_start_ns) / NS_PER_S)
            self._usage.stt(self._voice.provider, seconds)
        self._marks.speech_start_ns = None

    def on_transcript(self, text: str, language: str | None, final: bool) -> None:
        if final:
            self._marks.stt_final_ns = self._now()
            self._marks.language = language
        if text.strip():
            self._spawn(self._caption("visitor", text, f"u{self._marks.utterance}", final))
        if final:
            self._marks.utterance += 1

    def on_user_turn(self, text: str, language: str | None = None) -> None:
        """End of a buyer voice turn (called from the voice pipeline; never blocks it)."""
        if self._cfg.channel == MEETING_CHANNEL:
            return  # meeting speech arrives from the provider transport and meeting mode decides (ADR 0038)
        self._spawn(self.submit(text, language or self._marks.language, voice=True))

    def on_audio_started(self, filler: bool) -> None:
        """First frame of one queued utterance reached the speaker."""
        turn = self._turn
        if turn is not None and not turn.finished:
            turn.timeline.mark_audio(self._now(), filler)
        if not filler:
            self._tts.up()

    def on_barge_in(self) -> None:
        """The buyer talked over the agent: stop now, cut the turn (04-worker.md section 10)."""
        turn = self._turn
        if turn is None or turn.cut:
            return
        log.info("voice.barge_in", turn_id=turn.timeline.turn_id)
        self._cut(turn)
        if turn.task is not None and not turn.task.done():
            turn.task.cancel()

    def on_tts_error(self) -> None:
        self._tts.down()

    # -------------------------------------------------------------- data input

    async def on_data(self, topic: str, payload: bytes) -> None:
        """`chat` and `telemetry` packets from the widget (untrusted, size-capped)."""
        if topic == "chat":
            await self.on_chat(_chat_text(payload))
        elif topic == "telemetry":
            self._on_telemetry(_json_object(payload))

    async def on_chat(self, text: str) -> None:
        if self._idle is not None:
            self._idle.activity()
        await self.submit(text[:MAX_CHAT_CHARS], detect_text_language(text), voice=False)

    def _on_telemetry(self, message: dict[str, Any] | None) -> None:
        if message is None:
            return
        kind = message.get("type")
        if kind == "language" and isinstance(lang := message.get("language"), str):
            self.choose_language(lang)
        elif kind == "speaker" and isinstance(muted := message.get("muted"), bool):
            self.muted = muted
            if muted and self._voice is not None:
                self._voice.stop()

    # ------------------------------------------------------------------ turns

    async def answer(self, text: str, language: str | None = None) -> None:
        """Meeting mode (ADR 0038): one addressed question as a voice turn; returns when the reply has played.

        Meeting mode already recorded the participant's `utterance.final` (with `participant_id`), so this
        turn does not record it again. Cancelling the caller (pause, leave, screenshare, a newer question)
        cuts the turn's speech at once (hard rule 10)."""
        await self.submit(text, language, voice=True, record=False)
        turn = self._turn
        if turn is None or turn.task is None:
            return
        try:
            await asyncio.shield(turn.task)
        except asyncio.CancelledError:
            current = asyncio.current_task()
            if current is not None and not current.cancelling():
                return  # the turn was replaced by another one; this caller was not cancelled
            self._cut(turn)
            if not turn.task.done():
                turn.task.cancel()
                await asyncio.gather(turn.task, return_exceptions=True)
            raise

    async def submit(self, text: str, language: str | None, *, voice: bool, record: bool = True) -> None:
        text = text.strip()
        if not text or self.closed or self._brain is None:
            return
        async with self._lock:
            await self._stop_current()
            await self._brain.settle()
            self._observe_language(language or detect_text_language(text), text)
            self._turns += 1
            marks = self._marks
            now = self._now()
            timeline = TurnTimeline(
                turn_id=turn_ref(self._turns),
                voice=voice,
                started_ns=now,
                eos_ns=marks.eos_ns if voice else None,
                stt_final_ns=(marks.stt_final_ns or now) if voice else None,
            )
            self._marks = _Voice(utterance=marks.utterance)
            turn = _Turn(timeline=timeline, text=text, language=self.language)
            self._turn = turn
            self._last_typed = not voice
            self._events.turn_id = timeline.turn_id
            actor = EventActor.visitor
            if record:
                self._events.emit("utterance.final", {"text": text, "language": self.language}, actor=actor)
            if self._fillers is not None:
                self._fillers.picker.new_turn()
            turn.task = asyncio.ensure_future(self._run(turn))

    async def _stop_current(self) -> None:
        turn = self._turn
        if turn is None:
            return
        self._cut(turn)
        task = turn.task
        if task is not None and not task.done():
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)

    def _cut(self, turn: _Turn) -> None:
        """Stop the turn's speech; `utterance.interrupted` when the buyer did not hear all of it."""
        if turn.cut:
            return
        turn.cut = True
        playing = any(pb is not None and not pb.done() for _, pb in turn.spoken)
        if self._voice is not None and (playing or (turn.filler is not None and not turn.filler.done())):
            self._voice.stop()
        total, heard = len(turn.full()), len(turn.heard())
        if total > heard:
            self._events.emit(
                "utterance.interrupted", {"spoken_chars": heard, "total_chars": total}, actor=EventActor.agent
            )

    async def _run(self, turn: _Turn) -> None:
        assert self._brain is not None
        span = self._spans.begin(turn.timeline, self._cfg.channel)
        filler: asyncio.Task[None] | None = None
        interrupted = replied = False
        try:
            with self._spans.current(span):
                if turn.voice:
                    filler = asyncio.ensure_future(self._filler(turn))
                await self._brain.handle_turn(turn.text)
                replied = True
                await self._drain(turn)
        except asyncio.CancelledError:
            interrupted = True
            if replied:  # the loop already stored the full reply; keep only what the buyer heard
                self._brain.reply_interrupted(turn.heard())
            raise
        except Exception as exc:  # a broken turn must not end the session; the buyer can ask again
            log.exception(
                "conversation.turn_failed", turn_id=turn.timeline.turn_id, reason=type(exc).__name__
            )
        finally:
            if filler is not None:
                filler.cancel()
            self._finish(turn, span, interrupted or turn.cut)
        await self._after_turn()

    async def _drain(self, turn: _Turn) -> None:
        """Wait until the turn's audio has played (first-audio timing and `utterance.final` are complete)."""
        pending = [pb.wait() for _, pb in turn.spoken if pb is not None]
        if pending:
            with contextlib.suppress(TimeoutError):
                await asyncio.wait_for(asyncio.gather(*pending, return_exceptions=True), PLAYOUT_TIMEOUT_S)

    def _finish(self, turn: _Turn, span: Any, interrupted: bool) -> None:
        if turn.finished:
            return
        turn.finished = True
        timeline = turn.timeline
        timeline.ended_ns = self._now()
        text = turn.heard() if interrupted else turn.full()
        if text:
            payload = {"text": text, "language": turn.language}
            self._events.emit("utterance.final", payload, actor=EventActor.agent)
        if not turn.voice and not interrupted and turn.full():
            self._spawn(self._publish("chat", {"text": turn.full()[:MAX_CHAT_CHARS]}))
        latency = timeline.latency_payload()
        if latency is not None:
            self._events.emit("turn.latency", latency, latency_ms=latency["total_ms"])
            log.info("turn.latency", turn_id=timeline.turn_id, **latency)
        self._spans.finish(timeline, span, interrupted)

    async def _after_turn(self) -> None:
        brain = self._brain
        if brain is None or brain.control.end_reason is None:
            return
        if brain.control.end_reason in ABUSE_REASONS and self._abuse.abusive() is AbuseAction.WARN:
            # Section 14: the model is the abuse / off-topic classifier (it calls `end_session(abuse)` or
            # `end_session(off_topic)` after repeated attempts); the first time is a warning, not the end.
            brain.control.end_reason = None
            brain.control.closing_line = None
            log.info("abuse.warned", turn_id=self._events.turn_id)
            await self.say_line(self.lines().abuse_warning)
            return
        reason = END_REASONS.get(brain.control.end_reason, EndReason.buyer_done)
        await self.say_line(brain.control.closing_line or self.lines().closing, closing=True)
        if self._request_end is not None:
            self._request_end(reason)

    async def _filler(self, turn: _Turn) -> None:
        fillers, voice, eos = self._fillers, self._voice, turn.timeline.eos_ns
        if fillers is None or voice is None or eos is None:
            return
        due_ns = eos + int(self._cfg.filler_after_s * NS_PER_S)
        await asyncio.sleep(max(0.0, (due_ns - self._now()) / NS_PER_S))
        if turn.spoken or turn.cut or not self._aloud(turn):
            return
        text = fillers.take_text(turn.language)
        clip = fillers.clip_for(turn.language, text) if text is not None else None
        if text is not None and clip is not None:
            turn.filler = voice.say(text, clip)
            log.info("voice.filler", turn_id=turn.timeline.turn_id, language=turn.language)

    # ------------------------------------------------------------------ speech

    def _aloud(self, turn: _Turn | None) -> bool:
        return self._voice is not None and not self.muted and (turn is None or not turn.cut)

    async def speak(self, text: str) -> None:
        """`AgentServices.speak`: caption the sentence now, queue it on the TTS (never waits for playout)."""
        turn = self._turn
        if turn is None or turn.cut or turn.finished:
            return
        turn.captions += 1
        await self._caption("agent", text, f"{turn.timeline.turn_id}.{turn.captions}", True)
        turn.spoken.append((text, self._say_aloud(text) if self._aloud(turn) else None))

    def _say_aloud(self, text: str) -> Playback | None:
        assert self._voice is not None
        try:
            playback = self._voice.say(text)
        except Exception as exc:  # TTS down: the caption already went out
            log.warning("voice.say_failed", reason=type(exc).__name__)
            self._tts.down()
            playback = None
        else:
            self._usage.tts(self._voice.provider, len(text))
        if self._tts.should_notify():
            notice = self.lines().captions_only
            self._spawn(self._caption("agent", notice, "tts-down", True))
            self._spawn(self._publish("chat", {"text": notice}))
        return playback

    async def say_line(self, text: str, *, closing: bool = False) -> None:
        """A fixed line outside the loop (idle prompt, closing line) in the reply language; waits for it."""
        if closing:
            if self.closing_said:
                return
            self.closing_said = True
        line = localize(text, self.language)
        self._lines_said += 1
        await self._caption("agent", line, f"line-{self._lines_said}", True)
        if self._last_typed:
            await self._publish("chat", {"text": line})
        if not self._aloud(None):
            return
        playback = self._say_aloud(line)
        if playback is not None:
            with contextlib.suppress(TimeoutError):
                await asyncio.wait_for(playback.wait(), LINE_PLAYOUT_TIMEOUT_S)

    async def _caption(self, speaker: str, text: str, ref: str, final: bool) -> None:
        caption = {"speaker": speaker, "text": text[:MAX_CAPTION_CHARS], "final": final, "id": ref}
        await self._publish("captions", caption)

    async def _publish(self, topic: str, message: dict[str, Any]) -> None:
        try:
            await self._data.publish(topic, json.dumps(message, ensure_ascii=False).encode("utf-8"))
        except Exception as exc:  # the room may be closing; speech goes on
            log.warning("conversation.publish_failed", topic=topic, reason=type(exc).__name__)

    def publish_soon(self, topic: str, message: dict[str, Any]) -> None:
        """Fire-and-forget publish (event side effects such as `ui` show_booking)."""
        self._spawn(self._publish(topic, message))

    # ------------------------------------------------------------- LLM timing

    def on_llm_call(self, call: LlmCall) -> None:
        """`AgentServices.on_llm_call`: `llm_first_token_ms`, token usage and the turn's first-token mark."""
        if self._metrics is not None:
            self._metrics.llm_first_token(call.model, call.first_token_ms)
        self._usage.llm(call.model, call.input_tokens, call.output_tokens)
        if self._turn is not None and not self._turn.finished:
            request_ns = call.first_token_at_ns - call.first_token_ms * 1_000_000
            self._turn.timeline.mark_llm(request_ns, call.first_token_at_ns)

    # --------------------------------------------------------------- language

    def _observe_language(self, detected: str | None, text: str) -> None:
        old = self.language
        update = self._tracker.observe(self._lang, detected, text)
        self._lang = update.state
        if update.switched:
            self._switch(old, self.language)

    def choose_language(self, language: str) -> None:
        """The widget's language picker: switch at once when the language is supported."""
        lang = base_language(language)
        old = self.language
        if lang == old or lang not in self._cfg.languages:
            return
        self._lang = LanguageState(current=lang)
        self._switch(old, lang)

    def _switch(self, old: str, new: str) -> None:
        if self._voice is not None:
            self._voice.set_language(new)
        if self._brain is not None:
            self._brain.set_language(new)
        self._events.emit("language.switched", {"from": old, "to": new})
        log.info("language.switched", language=new)

    # ------------------------------------------------------------------ close

    async def aclose(self) -> None:
        self.closed = True
        turn = self._turn
        if turn is not None and turn.task is not None and not turn.task.done():
            turn.task.cancel()
            await asyncio.gather(turn.task, return_exceptions=True)
        for task in list(self._tasks):
            task.cancel()
        if self._tasks:
            await asyncio.gather(*self._tasks, return_exceptions=True)


def _chat_text(payload: bytes) -> str:
    """Widget chat is plain UTF-8 (ADR 0018); `{"text": ...}` is accepted too."""
    message = _json_object(payload)
    if message is not None:
        text = message.get("text")
        return text[:MAX_CHAT_CHARS] if isinstance(text, str) else ""
    return payload[: MAX_CHAT_CHARS * 4].decode("utf-8", errors="replace")[:MAX_CHAT_CHARS]


def _json_object(payload: bytes) -> dict[str, Any] | None:
    if len(payload) > 16_384:
        return None
    try:
        value = json.loads(payload.decode("utf-8"))
    except (UnicodeDecodeError, ValueError):
        return None
    return value if isinstance(value, dict) else None


def supported_languages(persona_languages: Sequence[str], voice_languages: Sequence[str]) -> tuple[str, ...]:
    """Session languages: the persona's languages the voice pipeline can speak, persona order kept."""
    voice = {base_language(v) for v in voice_languages}
    out: list[str] = []
    for lang in persona_languages:
        base = base_language(lang)
        if base in voice and base not in out:
            out.append(base)
    return tuple(out) or (base_language(voice_languages[0]) if voice_languages else "en",)
