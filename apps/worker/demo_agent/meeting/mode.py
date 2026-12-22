"""Meeting mode loop (04-worker.md section 12; ADRs 0004, 0038).

Transport events -> participants, commands, disclosure, addressed decision, answers. Events are read without
waiting for answers: an answer runs as its own task, so a command ("Eva, pause", "stop recording", "leave") is
applied as soon as it is transcribed and cancels an answer in progress (hard rule 10: within 1 second). One
failing event is logged and skipped; it never ends the loop.

Also here: the question queue (a second person's question waits for the current answer), the participant
screenshare pause, the 60-minute cap and leaving 30 s after the last human left, and the controls the meeting
tools act on (`MeetingControls`).
"""

from __future__ import annotations

import asyncio
import dataclasses
import time
from collections.abc import Awaitable, Callable, Mapping, Sequence
from dataclasses import dataclass, field
from enum import StrEnum
from typing import Any

import structlog

from demo_agent.contracts import models as c
from demo_agent.contracts.models import (
    EndReason,
    MeetingBotState,
    MeetingCommand,
    MeetingCommandKind,
    MeetingCommandSource,
)
from demo_agent.meeting import lines as lines_mod
from demo_agent.meeting.addressed import AddressedDecider
from demo_agent.meeting.chat import ChatGuard, VettedChat, strip_markdown
from demo_agent.meeting.commands import match_command
from demo_agent.meeting.disclosure import SPEAK_AFTER_S, disclosure_text, spoken_disclosure
from demo_agent.meeting.echo import EchoGuard
from demo_agent.meeting.events import (
    AudioFrame,
    BotStateChange,
    ChatPost,
    ParticipantJoined,
    ParticipantLeft,
    ScreenshareChanged,
    TransportEvent,
    Utterance,
    is_own,
)
from demo_agent.meeting.participants import ParticipantSync, ParticipantTracker
from demo_agent.meeting.questions import Question, QuestionQueue
from demo_agent.meeting.stage import (
    PersonaMessage,
    PresenceMessage,
    StageMessage,
    StagePublisher,
)
from demo_agent.meeting.transport_ws import MeetingTransport, TransportLostError
from demo_agent.tools.base import MeetingActionOutcome

log = structlog.get_logger(__name__)

_EN = lines_mod.load("en").replies
PAUSED_REPLY = _EN.paused
RECORDING_STOPPED_CHAT = _EN.recording_stopped
NOT_RECORDING_CHAT = _EN.not_recording
CLOSING_LINE = _EN.closing

MAX_MEETING_MINUTES = 60.0
ALONE_GRACE_S = 30.0
WATCH_TICK_S = 1.0

Respond = Callable[[str, str], Awaitable[str]]  # (speaker name, question) -> reply ("" when already spoken)


class Presence(StrEnum):
    active = "active"
    paused = "paused"


@dataclass(frozen=True)
class MeetingPersona:
    name: str
    tenant: str
    product: str
    aliases: tuple[str, ...] = ()
    language: str = lines_mod.DEFAULT_LANGUAGE
    disclosure_texts: Mapping[str, str] = field(default_factory=dict)


@dataclass(frozen=True)
class MeetingLimits:
    max_minutes: float = MAX_MEETING_MINUTES
    alone_grace_s: float = ALONE_GRACE_S
    tick_s: float | None = WATCH_TICK_S  # real-time timer checks; None = only after each event (replays)


@dataclass
class MeetingServices:
    """Optional collaborators; defaults are in-memory."""

    tracker: ParticipantTracker | None = None
    sync: ParticipantSync | None = None
    stage: StagePublisher | None = None
    audio_sink: Callable[[AudioFrame], None] | None = None
    echo: EchoGuard | None = None
    chat_guard: ChatGuard | None = None


@dataclass
class MeetingState:
    presence: Presence = Presence.active
    recording: bool = True
    joined_at: float | None = None
    host_has_spoken: bool = False
    disclosure_spoken: bool = False
    left: bool = False
    end_reason: EndReason | None = None
    recording_stopped_at: float | None = None
    screenshare_by: str | None = None
    output: str = "screenshare"
    alone_since: float | None = None
    commands: list[tuple[MeetingCommandKind, MeetingCommandSource, float]] = field(default_factory=list)


class MeetingMode:
    def __init__(
        self,
        transport: MeetingTransport,
        persona: MeetingPersona,
        decider: AddressedDecider,
        respond: Respond,
        *,
        recorded: bool = True,
        on_event: Callable[[str, dict[str, Any]], None] | None = None,
        clock: Callable[[], float] = time.monotonic,
        limits: MeetingLimits | None = None,
        services: MeetingServices | None = None,
    ) -> None:
        self._transport = transport
        self._persona = persona
        self._decider = decider
        self._respond = respond
        self._on_event = on_event or (lambda _t, _p: None)
        self._clock = clock
        self._limits = limits or MeetingLimits(tick_s=None)
        svc = services or MeetingServices()
        self._svc = svc
        self.tracker = svc.tracker or ParticipantTracker(transport.bot_participant_id)
        transport_echo = getattr(transport, "echo", None)
        self.echo = svc.echo or (
            transport_echo
            if isinstance(transport_echo, EchoGuard)
            else EchoGuard(transport.bot_participant_id, clock)
        )
        self._lines = lines_mod.load(persona.language)
        self.state = MeetingState(recording=recorded)
        self.queue = QuestionQueue()
        self._answer_task: asyncio.Task[None] | None = None
        self._current: Question | None = None

    # ------------------------------------------------------------------------------------------ loop

    @property
    def answering(self) -> bool:
        return self._answer_task is not None and not self._answer_task.done()

    async def run(self) -> EndReason:
        """Runs until the bot leaves or the meeting ends; returns the session's end reason."""
        watchdog = asyncio.ensure_future(self._watch()) if self._limits.tick_s else None
        try:
            async for event in self._transport.events():
                # After leaving, keep draining until the transport ends (it re-sends `leave` if the socket
                # dropped), but handle nothing.
                if self.state.left or self._ignored(event):
                    continue
                try:
                    await self._dispatch(event)
                    await self.check_timers()
                except Exception as exc:  # one bad event must not stop the agent obeying commands
                    log.error("meeting.event_failed", kind=type(event).__name__, error=type(exc).__name__)
                if self._svc.sync is not None:
                    self._svc.sync.maybe_sync()
        except TransportLostError:
            log.error("meeting.transport_lost")
            self.state.end_reason = self.state.end_reason or EndReason.worker_error
        finally:
            if watchdog is not None:
                watchdog.cancel()
                await asyncio.gather(watchdog, return_exceptions=True)
            await self._finish_tasks()
            if self._svc.sync is not None:
                await self._svc.sync.flush()
        return self.state.end_reason or EndReason.meeting_ended

    async def _watch(self) -> None:
        assert self._limits.tick_s is not None
        while not self.state.left:
            await asyncio.sleep(self._limits.tick_s)
            try:
                await self.check_timers()
            except Exception as exc:
                log.error("meeting.timer_failed", error=type(exc).__name__)

    def _ignored(self, event: TransportEvent) -> bool:
        if is_own(event, self._transport.bot_participant_id):
            return True
        # Echo guard: the bot's own speech transcribed back under another id carries the persona's name.
        return (
            isinstance(event, Utterance) and event.speaker_name.strip().lower() == self._persona.name.lower()
        )

    async def _dispatch(self, event: TransportEvent) -> None:
        if isinstance(event, BotStateChange):
            await self._on_state(event.state)
        elif isinstance(event, Utterance):
            await self._on_utterance(event)
        elif isinstance(event, ChatPost):
            await self._on_chat(event)
        elif isinstance(event, ParticipantJoined):
            self.tracker.joined(event.participant)
        elif isinstance(event, ParticipantLeft):
            self.tracker.left(event.participant_id)
            if event.participant_id == self.state.screenshare_by:
                await self._on_screenshare(ScreenshareChanged(event.participant_id, False, event.at))
        elif isinstance(event, ScreenshareChanged):
            await self._on_screenshare(event)
        elif self.echo.allows(event) and self._svc.audio_sink is not None:
            self._svc.audio_sink(event)

    # ------------------------------------------------------------------------------------------ timers

    async def check_timers(self) -> None:
        """Spoken disclosure after 10 s, the meeting cap and leave-when-alone. Called after every event
        and every `tick_s`."""
        if self.state.left or self.state.joined_at is None:
            return
        now = self._clock()
        if not self.state.disclosure_spoken and now - self.state.joined_at >= SPEAK_AFTER_S:
            await self._speak_disclosure()
        if now - self.state.joined_at >= self._limits.max_minutes * 60:
            await self._end(EndReason.max_duration, self._lines.replies.time_limit)
            return
        if not self.tracker.seen_anyone or self.tracker.humans_present > 0:
            self.state.alone_since = None
            return
        if self.state.alone_since is None:
            self.state.alone_since = now
        elif now - self.state.alone_since >= self._limits.alone_grace_s:
            log.info("meeting.alone_leaving")
            await self._end(EndReason.meeting_ended, None)

    # ------------------------------------------------------------------------------------------ commands

    async def handle_command_message(self, message: MeetingCommand) -> None:
        """`MeetingCommand` [`meeting.command.<session_id>`] from the control plane."""
        await self.apply_command(MeetingCommandKind(message.command), MeetingCommandSource(message.by))

    async def apply_command(self, command: MeetingCommandKind, by: MeetingCommandSource) -> None:
        """Voice, chat and control-plane commands all land here."""
        self.state.commands.append((command, by, self._clock()))
        self._emit("meeting.command", {"command": command.value, "by": by.value})
        if command is MeetingCommandKind.stop_recording:
            await self._stop_recording()
            return
        if command is MeetingCommandKind.resume:
            await self._set_presence(Presence.active)
            self._next_question()
            return
        if command is MeetingCommandKind.pause:
            self.queue.clear()
            await self._cancel_answer()
            if self.state.presence is Presence.active:
                await self._set_presence(Presence.paused)
                await self._say(self._lines.replies.paused)
            return
        reason = EndReason.admin_ended if by is MeetingCommandSource.api else EndReason.buyer_done
        await self._end(reason, self._lines.replies.closing)

    async def _stop_recording(self) -> None:
        if not self.state.recording:
            await self._transport.send_chat(self._lines.replies.not_recording)
            return
        self.state.recording = False
        self.state.recording_stopped_at = self._clock()
        await self._transport.stop_recording()
        await self._transport.send_chat(self._lines.replies.recording_stopped)

    async def _set_presence(self, presence: Presence) -> None:
        changed = self.state.presence is not presence
        self.state.presence = presence
        if changed:
            await self._stage(PresenceMessage(state=presence.value))

    async def _end(self, reason: EndReason, line: str | None) -> None:
        if self.state.left:
            return
        self.state.left = True
        self.state.end_reason = reason
        self.queue.clear()
        await self._cancel_answer()
        if line:
            await self._transport.speak(line)
            self._decider.agent_spoke(line)
        await self._transport.leave()

    # ------------------------------------------------------------------------------------------ events

    async def _on_state(self, state: MeetingBotState) -> None:
        if state is MeetingBotState.in_call and self.state.joined_at is None:
            p = self._persona
            await self._transport.send_chat(
                disclosure_text(
                    p.name, p.tenant, p.product, self.state.recording, p.language, p.disclosure_texts
                )
            )
            self.state.joined_at = self._clock()  # only after the disclosure is posted
            await self._stage(PersonaMessage(name=p.name[:100]))
        elif state in (MeetingBotState.left, MeetingBotState.failed) and not self.state.left:
            self.state.left = True
            if state is MeetingBotState.failed:
                self.state.end_reason = EndReason.worker_error
            elif self.tracker.humans_present > 0 and self.state.joined_at is not None:
                # Only a bot that was admitted can be removed from the call; leaving the lobby (waiting-room
                # timeout, not admitted) is the meeting ending for the agent (task 2.7).
                self.state.end_reason = EndReason.removed_from_meeting
            else:
                self.state.end_reason = EndReason.meeting_ended

    async def _speak_disclosure(self) -> None:
        if (
            self.state.disclosure_spoken
            or self.state.presence is Presence.paused
            or self.state.joined_at is None
        ):
            return
        self.state.disclosure_spoken = True
        p = self._persona
        await self._say(spoken_disclosure(p.name, p.tenant, self.state.recording, p.language))

    async def _on_utterance(self, utterance: Utterance) -> None:
        self.tracker.spoke(utterance)
        if not utterance.is_rep and self.tracker.is_rep(utterance.speaker_id):
            utterance = dataclasses.replace(utterance, is_rep=True)
        self._emit(
            "utterance.final",
            {
                "text": utterance.text,
                "language": utterance.language or self._persona.language,
                "speaker_name": utterance.speaker_name,
                "confidence": None,
                "participant_id": utterance.speaker_id,
                "duration_ms": utterance.duration_ms,
            },
        )
        command = match_command(utterance.text, self._persona.name, self._persona.aliases)
        if command is not None:
            await self.apply_command(command, MeetingCommandSource.voice)
            return
        if utterance.is_rep and not self.state.host_has_spoken:
            self.state.host_has_spoken = True
            await self._speak_disclosure()
        decision = await self._decider.on_utterance(utterance)
        if decision.addressed:
            question = decision.question or utterance.text
            self._request(Question(utterance.speaker_id, decision.speaker, question))

    async def _on_chat(self, post: ChatPost) -> None:
        command = match_command(post.text, self._persona.name, self._persona.aliases)
        if command is not None:
            await self.apply_command(command, MeetingCommandSource.chat)
            return
        decision = await self._decider.on_chat(post)
        if decision.addressed:
            self._request(Question(post.sender_id, post.sender_name, post.text, in_chat=True))

    async def _on_screenshare(self, event: ScreenshareChanged) -> None:
        """A participant shares: stop narrating, say so once, take questions again when the share ends."""
        if event.on:
            already = self.state.screenshare_by is not None
            self.state.screenshare_by = event.participant_id
            if already:
                return
            current = self._current if self.answering else None
            await self._cancel_answer()
            if current is not None:
                self.queue.push(current, front=True)
            if self._may_speak():
                await self._say(self._lines.replies.screenshare_wait)
        elif event.participant_id == self.state.screenshare_by:
            self.state.screenshare_by = None
            self._next_question()

    # ------------------------------------------------------------------------------------------ answers

    def _may_speak(self) -> bool:
        # Never before the disclosure is posted, never while paused, never after leaving.
        return (
            self.state.joined_at is not None
            and self.state.presence is Presence.active
            and not self.state.left
        )

    def _request(self, question: Question) -> None:
        if not self._may_speak():
            return
        busy = self.answering and self._current is not None
        if self.state.screenshare_by is not None or (
            busy and self._current is not None and self._current.speaker_id != question.speaker_id
        ):
            self.queue.push(question)
            return
        if self._answer_task is not None and not self._answer_task.done():
            self._answer_task.cancel()  # the same person asked again: the newest request replaces theirs
        self._start(question, announce=False)

    def _start(self, question: Question, *, announce: bool) -> None:
        self._current = question
        task = asyncio.ensure_future(self._answer(question, announce))
        self._answer_task = task
        task.add_done_callback(_log_task_failure)
        task.add_done_callback(self._after_answer)

    def _after_answer(self, task: asyncio.Task[None]) -> None:
        if task is self._answer_task:
            self._next_question()

    def _next_question(self) -> None:
        if self.answering or not self._may_speak() or self.state.screenshare_by is not None:
            return
        question = self.queue.pop()
        if question is not None:
            self._start(question, announce=True)

    async def _answer(self, question: Question, announce: bool) -> None:
        if announce and not question.in_chat:
            await self._say(self._lines.replies.next_question.format(name=question.speaker))
        reply = await self._respond(question.speaker, question.text)
        if not reply.strip() or not self._may_speak():  # paused or left while the reply was being prepared
            return
        if question.in_chat:
            await self._transport.send_chat(strip_markdown(reply))
        else:
            await self._say(reply)

    async def _cancel_answer(self) -> None:
        task, self._answer_task = self._answer_task, None
        if task is None or task.done() or task is asyncio.current_task():
            return  # a tool inside the answer (leave_meeting) must not cancel itself
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)

    async def _finish_tasks(self) -> None:
        self.queue.clear()
        task = self._answer_task
        if task is not None and not self.state.left:
            # The meeting ended normally: let the last answer finish, then stop.
            await asyncio.gather(task, return_exceptions=True)
        if task is not None and not task.done():
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)

    async def _say(self, text: str) -> None:
        await self._transport.speak(text)
        self._decider.agent_spoke(text)

    async def speak(self, text: str) -> None:
        """The agent loop's speech output in meetings: dropped unless the agent may speak now."""
        if self._may_speak():
            await self._say(text)

    @property
    def may_speak(self) -> bool:
        return self._may_speak()

    @property
    def free_to_present(self) -> bool:
        """Nothing else wants the floor: may speak, no answer running or waiting, nobody sharing."""
        return (
            self._may_speak()
            and not self.answering
            and len(self.queue) == 0
            and self.state.screenshare_by is None
        )

    async def speak_turn(self, work: Callable[[], Awaitable[object]]) -> bool:
        """Agent-initiated talk (opening slides) run as the current answer, so pause, leave, a participant's
        screenshare or a new question cancel it exactly like an answer (hard rule 10). Returns False when it
        did not run to the end."""
        if not self.free_to_present:
            return False
        self._current = None

        async def run() -> None:
            await work()

        task = asyncio.ensure_future(run())
        self._answer_task = task
        task.add_done_callback(_log_task_failure)
        task.add_done_callback(self._after_answer)
        await asyncio.gather(task, return_exceptions=True)
        return not task.cancelled() and task.exception() is None

    async def end(self, reason: EndReason = EndReason.meeting_ended) -> None:
        """The session ends for a reason outside the meeting (lifecycle limit, SIGTERM): leave without a line
        (the lifecycle already spoke its closing line through `speak`)."""
        await self._end(reason, None)

    async def _stage(self, message: StageMessage) -> None:
        if self._svc.stage is None:
            return
        try:
            await self._svc.stage.publish(message)
        except Exception as exc:  # the stage page is cosmetic; never break meeting mode over it
            log.warning("meeting.stage_publish_failed", error=type(exc).__name__)

    def _emit(self, event_type: str, payload: dict[str, Any]) -> None:
        try:
            self._on_event(event_type, payload)
        except Exception as exc:
            log.warning("meeting.emit_failed", event=event_type, error=type(exc).__name__)

    # ------------------------------------------------------------------------------------------ tools

    async def post_chat(self, text: str) -> MeetingActionOutcome:
        guard = self._svc.chat_guard
        vetted = guard(text) if guard is not None else VettedChat(strip_markdown(text))
        for question in vetted.open_questions:
            self._emit("open_question", {"text": question})
        if not vetted.text.strip():
            return MeetingActionOutcome(False, "Nothing to post after clean-up.", c.ErrorCode.INVALID_ARGS)
        await self._transport.send_chat(vetted.text)
        return MeetingActionOutcome(True, "Posted in the meeting chat.")

    async def set_presence(self, state: str) -> MeetingActionOutcome:
        presence = Presence(state)
        if presence is Presence.paused:
            self.queue.clear()
        await self._set_presence(presence)
        return MeetingActionOutcome(True, f"Presence set to {presence.value}.")

    async def switch_output(self, mode: str) -> MeetingActionOutcome:
        await self._transport.switch_output(mode)
        self.state.output = mode
        return MeetingActionOutcome(True, f"Video output switched to {mode}.")

    async def leave_meeting(self, reason: str, goodbye_line: str | None) -> MeetingActionOutcome:
        log.info("meeting.leave_tool", reason_chars=len(reason))
        await self._end(EndReason.buyer_done, goodbye_line or self._lines.replies.closing)
        return MeetingActionOutcome(True, "Left the meeting.")


def _log_task_failure(task: asyncio.Task[None]) -> None:
    if not task.cancelled() and task.exception() is not None:
        log.error("meeting.task_failed", error=type(task.exception()).__name__)


def responder_from_lines(lines: Sequence[str], delay_s: float = 0.0) -> Respond:
    """A scripted responder for tests and the offline spike; `delay_s` stands in for LLM time."""
    queue = list(lines)

    async def respond(_speaker: str, _question: str) -> str:
        if delay_s:
            await asyncio.sleep(delay_s)
        return queue.pop(0) if queue else ""

    return respond


def agent_responder(handle_turn: Callable[[str], Awaitable[object]]) -> Respond:
    """Meeting answers through the agent loop (task 1.6). The loop speaks through `MeetingMode.speak`
    (its `AgentServices.speak`), so the reply text is not returned again."""

    async def respond(speaker: str, question: str) -> str:
        await handle_turn(f"{speaker}: {question}")
        return ""

    return respond
