"""Meeting mode loop (04-worker.md section 12): events -> commands, disclosure, addressed decision, reply."""

from __future__ import annotations

import asyncio
import contextlib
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
from demo_agent.meeting.transport_ws import BotStateChange, ChatPost, MeetingTransport, Utterance, is_own

log = structlog.get_logger(__name__)

PAUSED_REPLY = "Sure, I'll wait."
RECORDING_STOPPED_CHAT = "Recording stopped. The call is no longer being recorded."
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
    pause_acknowledged: bool = False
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

    async def run(self) -> None:
        try:
            async for event in self._transport.events():
                if is_own(event, self._transport.bot_participant_id):
                    continue
                if isinstance(event, BotStateChange):
                    await self._on_state(event.state)
                elif isinstance(event, Utterance):
                    await self._on_utterance(event)
                else:
                    await self._on_chat(event)
        finally:
            if self._disclosure_timer is not None:
                self._disclosure_timer.cancel()
                with contextlib.suppress(asyncio.CancelledError):
                    await self._disclosure_timer

    async def apply_command(self, command: MeetingCommandKind, by: MeetingCommandSource) -> None:
        """Voice, chat and control-plane (`MeetingCommand` message) commands all land here."""
        self.state.commands.append((command, by, self._clock()))
        self._on_event("meeting.command", {"command": command.value, "by": by.value})
        if command is MeetingCommandKind.pause:
            if self.state.presence is Presence.active:
                self.state.presence = Presence.paused
                await self._say(PAUSED_REPLY)
        elif command is MeetingCommandKind.resume:
            self.state.presence = Presence.active
        elif command is MeetingCommandKind.stop_recording:
            if self.state.recording:
                self.state.recording = False
                self.state.recording_stopped_at = self._clock()
                await self._transport.send_chat(RECORDING_STOPPED_CHAT)
        else:
            await self._say(CLOSING_LINE)
            await self._transport.leave()

    async def _on_state(self, state: MeetingBotState) -> None:
        self._on_event("meeting.state", {"to": state.value})
        if state is MeetingBotState.in_call and self.state.joined_at is None:
            self.state.joined_at = self._clock()
            p = self._persona
            await self._transport.send_chat(
                disclosure_text(p.name, p.tenant, p.product, self.state.recording)
            )
            self._disclosure_timer = asyncio.ensure_future(self._disclose_after(SPEAK_AFTER_S))

    async def _disclose_after(self, seconds: float) -> None:
        await asyncio.sleep(seconds)
        await self._speak_disclosure()

    async def _speak_disclosure(self) -> None:
        if self.state.disclosure_spoken or self.state.presence is Presence.paused:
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
        if decision.addressed and self.state.presence is Presence.active:
            await self._answer(decision.speaker, decision.question or utterance.text)

    async def _on_chat(self, post: ChatPost) -> None:
        command = match_command(post.text, self._persona.name, self._persona.aliases)
        if command is not None:
            await self.apply_command(command, MeetingCommandSource.chat)
            return
        decision = await self._decider.on_chat(post)
        if decision.addressed and self.state.presence is Presence.active:
            await self._transport.send_chat(await self._respond(post.sender_name, post.text))

    async def _answer(self, speaker: str, question: str) -> None:
        reply = await self._respond(speaker, question)
        if reply.strip():
            await self._say(reply)

    async def _say(self, text: str) -> None:
        await self._transport.speak(text)
        self._decider.agent_spoke(text)


def responder_from_lines(lines: Sequence[str]) -> Respond:
    """A scripted responder for tests and the offline spike."""
    queue = list(lines)

    async def respond(_speaker: str, _question: str) -> str:
        return queue.pop(0) if queue else ""

    return respond
