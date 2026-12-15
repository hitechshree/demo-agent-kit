"""Meeting mode loop (04-worker.md section 12): events -> commands, disclosure, addressed decision, reply.

Events are read without waiting for answers: an answer runs as its own task, so a command ("Eva, pause",
"stop recording", "leave") is applied as soon as it is transcribed and cancels an answer in progress (hard
rule 10: within 1 second). One failing event is logged and skipped; it never ends the loop.
"""

from __future__ import annotations

import asyncio
import time
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, field
from enum import StrEnum
from typing import Any

import structlog

from demo_agent.contracts.models import MeetingBotState, MeetingCommandKind, MeetingCommandSource
from demo_agent.meeting.addressed import AddressedDecider
from demo_agent.meeting.commands import match_command
from demo_agent.meeting.disclosure import SPEAK_AFTER_S, disclosure_text, spoken_disclosure
from demo_agent.meeting.transport_ws import (
    BotStateChange,
    ChatPost,
    MeetingTransport,
    TransportEvent,
    Utterance,
    is_own,
)

log = structlog.get_logger(__name__)

PAUSED_REPLY = "Sure, I'll wait."
RECORDING_STOPPED_CHAT = "Recording stopped. The call is no longer being recorded."
NOT_RECORDING_CHAT = "This call is not being recorded."
CLOSING_LINE = "Thanks everyone, I'll drop off now. The team will follow up with a summary."

Respond = Callable[[str, str], Awaitable[str]]  # (speaker name, question) -> spoken reply


class Presence(StrEnum):
    active = "active"
    paused = "paused"


@dataclass(frozen=True)
class MeetingPersona:
    name: str
    tenant: str
    product: str
    aliases: tuple[str, ...] = ()


@dataclass
class MeetingState:
    presence: Presence = Presence.active
    recording: bool = True
    joined_at: float | None = None
    host_has_spoken: bool = False
    disclosure_spoken: bool = False
    left: bool = False
    recording_stopped_at: float | None = None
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
    ) -> None:
        self._transport = transport
        self._persona = persona
        self._decider = decider
        self._respond = respond
        self._on_event = on_event or (lambda _t, _p: None)
        self._clock = clock
        self.state = MeetingState(recording=recorded)
        self._disclosure_timer: asyncio.Task[None] | None = None
        self._answer_task: asyncio.Task[None] | None = None

    @property
    def answering(self) -> bool:
        return self._answer_task is not None and not self._answer_task.done()

    async def run(self) -> None:
        try:
            async for event in self._transport.events():
                if self._ignored(event):
                    continue
                try:
                    await self._dispatch(event)
                except Exception as exc:  # one bad event must not stop the agent obeying commands
                    log.error("meeting.event_failed", kind=type(event).__name__, error=type(exc).__name__)
                if self.state.left:
                    break
        finally:
            await self._finish_tasks()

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
        else:
            await self._on_chat(event)

    async def apply_command(self, command: MeetingCommandKind, by: MeetingCommandSource) -> None:
        """Voice, chat and control-plane (`MeetingCommand` message) commands all land here."""
        self.state.commands.append((command, by, self._clock()))
        self._on_event("meeting.command", {"command": command.value, "by": by.value})
        if command is MeetingCommandKind.stop_recording:
            await self._stop_recording()
            return
        if command is MeetingCommandKind.resume:
            self.state.presence = Presence.active
            return
        await self._cancel_answer()
        if command is MeetingCommandKind.pause:
            if self.state.presence is Presence.active:
                self.state.presence = Presence.paused
                await self._say(PAUSED_REPLY)
            return
        self.state.left = True
        await self._say(CLOSING_LINE)
        await self._transport.leave()

    async def _stop_recording(self) -> None:
        if not self.state.recording:
            await self._transport.send_chat(NOT_RECORDING_CHAT)
            return
        self.state.recording = False
        self.state.recording_stopped_at = self._clock()
        await self._transport.stop_recording()
        await self._transport.send_chat(RECORDING_STOPPED_CHAT)

    async def _on_state(self, state: MeetingBotState) -> None:
        self._on_event("meeting.state", {"to": state.value})
        if state is MeetingBotState.in_call and self.state.joined_at is None:
            p = self._persona
            await self._transport.send_chat(
                disclosure_text(p.name, p.tenant, p.product, self.state.recording)
            )
            self.state.joined_at = self._clock()  # only after the disclosure is posted
            self._disclosure_timer = asyncio.ensure_future(self._disclose_after(SPEAK_AFTER_S))
            self._disclosure_timer.add_done_callback(_log_task_failure)
        elif state in (MeetingBotState.left, MeetingBotState.failed):
            self.state.left = True

    async def _disclose_after(self, seconds: float) -> None:
        await asyncio.sleep(seconds)
        await self._speak_disclosure()

    async def _speak_disclosure(self) -> None:
        if (
            self.state.disclosure_spoken
            or self.state.presence is Presence.paused
            or self.state.joined_at is None
        ):
            return
        self.state.disclosure_spoken = True
        await self._say(spoken_disclosure(self._persona.name, self._persona.tenant, self.state.recording))

    async def _on_utterance(self, utterance: Utterance) -> None:
        command = match_command(utterance.text, self._persona.name, self._persona.aliases)
        if command is not None:
            await self.apply_command(command, MeetingCommandSource.voice)
            return
        if utterance.is_rep and not self.state.host_has_spoken:
            self.state.host_has_spoken = True
            await self._speak_disclosure()
        decision = await self._decider.on_utterance(utterance)
        if decision.addressed and self._may_speak():
            self._start_answer(decision.speaker, decision.question or utterance.text, in_chat=False)

    async def _on_chat(self, post: ChatPost) -> None:
        command = match_command(post.text, self._persona.name, self._persona.aliases)
        if command is not None:
            await self.apply_command(command, MeetingCommandSource.chat)
            return
        decision = await self._decider.on_chat(post)
        if decision.addressed and self._may_speak():
            self._start_answer(post.sender_name, post.text, in_chat=True)

    def _may_speak(self) -> bool:
        # Never before the disclosure is posted, never while paused, never after leaving.
        return (
            self.state.joined_at is not None
            and self.state.presence is Presence.active
            and not self.state.left
        )

    def _start_answer(self, speaker: str, question: str, *, in_chat: bool) -> None:
        """The newest addressed request replaces one still being answered."""
        if self._answer_task is not None and not self._answer_task.done():
            self._answer_task.cancel()
        self._answer_task = asyncio.ensure_future(self._answer(speaker, question, in_chat))
        self._answer_task.add_done_callback(_log_task_failure)

    async def _answer(self, speaker: str, question: str, in_chat: bool) -> None:
        reply = await self._respond(speaker, question)
        if not reply.strip() or not self._may_speak():  # paused or left while the reply was being prepared
            return
        if in_chat:
            await self._transport.send_chat(reply)
        else:
            await self._say(reply)

    async def _cancel_answer(self) -> None:
        task, self._answer_task = self._answer_task, None
        if task is not None and not task.done():
            task.cancel()
            await asyncio.gather(task, return_exceptions=True)

    async def _finish_tasks(self) -> None:
        if self._answer_task is not None and not self.state.left:
            # The meeting ended normally: let the last answer finish, then stop.
            await asyncio.gather(self._answer_task, return_exceptions=True)
        for task in (self._answer_task, self._disclosure_timer):
            if task is not None and not task.done():
                task.cancel()
        pending = [t for t in (self._answer_task, self._disclosure_timer) if t is not None]
        if pending:
            await asyncio.gather(*pending, return_exceptions=True)

    async def _say(self, text: str) -> None:
        await self._transport.speak(text)
        self._decider.agent_spoke(text)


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
