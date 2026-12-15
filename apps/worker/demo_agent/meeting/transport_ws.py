"""Meeting transport: what the worker receives from and sends to a meeting (04-worker.md section 12.1).

The provider adapter (Recall.ai Output Media real-time websocket) is not built yet: no RECALL_API_KEY is
configured, so meetings run on `FakeMeetingTransport` (07-infra-config.md: "meetings disabled if empty (fake
transport used)").
ADR 0004 records the interface and what the real adapter must map.
"""

from __future__ import annotations

import asyncio
import contextlib
import time
from collections.abc import AsyncIterator, Sequence
from dataclasses import dataclass, field
from typing import Protocol

from demo_agent.contracts.models import MeetingBotState


@dataclass(frozen=True)
class Utterance:
    """One final transcript segment from one participant (speaker-attributed by the provider)."""

    speaker_id: str
    speaker_name: str
    text: str
    at: float = field(default_factory=time.monotonic)
    is_rep: bool = False  # host or a tenant user (handover rule 3)


@dataclass(frozen=True)
class ChatPost:
    sender_id: str
    sender_name: str
    text: str
    at: float = field(default_factory=time.monotonic)


@dataclass(frozen=True)
class BotStateChange:
    state: MeetingBotState
    at: float = field(default_factory=time.monotonic)


TransportEvent = Utterance | ChatPost | BotStateChange


class MeetingTransport(Protocol):
    @property
    def bot_participant_id(self) -> str: ...

    def events(self) -> AsyncIterator[TransportEvent]: ...

    async def send_chat(self, text: str) -> None: ...

    async def speak(self, text: str) -> None:
        """Spike stand-in for agent audio; the real path plays TTS into the room the stage page renders."""
        ...

    async def stop_recording(self) -> None:
        """Ask the provider to stop recording the call now."""
        ...

    async def leave(self) -> None: ...


def is_own(event: TransportEvent, bot_participant_id: str) -> bool:
    """The bot hears itself in the meeting; its own audio and chat are dropped (12.1)."""
    if isinstance(event, Utterance):
        return event.speaker_id == bot_participant_id
    if isinstance(event, ChatPost):
        return event.sender_id == bot_participant_id
    return False


@dataclass(frozen=True)
class Scripted:
    """An event of a fake meeting, delivered `after_s` seconds after the previous one."""

    after_s: float
    event: TransportEvent


class VirtualClock:
    """A monotonic clock that only moves when told to (offline replays and tests)."""

    def __init__(self, start: float = 1000.0) -> None:
        self.now = start

    def __call__(self) -> float:
        return self.now

    def advance(self, seconds: float) -> None:
        self.now += seconds


class FakeMeetingTransport:
    """Replays a scripted meeting and records what the bot said, posted and did.

    With a `VirtualClock`, the script's gaps advance that clock instead of sleeping, so a 10-minute meeting
    replays instantly with realistic timestamps.
    """

    def __init__(
        self,
        script: Sequence[Scripted],
        bot_participant_id: str = "bot",
        clock: VirtualClock | None = None,
    ) -> None:
        self._script = tuple(script)
        self._bot = bot_participant_id
        self._clock = clock
        self._left = asyncio.Event()
        self.chat: list[str] = []
        self.spoken: list[str] = []
        self.recording_stopped = False
        self.left = False

    @property
    def bot_participant_id(self) -> str:
        return self._bot

    def _now(self) -> float:
        return self._clock() if self._clock is not None else time.monotonic()

    async def events(self) -> AsyncIterator[TransportEvent]:
        for item in self._script:
            if self._clock is not None:
                self._clock.advance(item.after_s)
                await asyncio.sleep(0)
            elif item.after_s > 0:
                with contextlib.suppress(TimeoutError):
                    await asyncio.wait_for(self._left.wait(), timeout=item.after_s)
            if self._left.is_set():
                return
            yield _stamped(item.event, self._now())

    async def send_chat(self, text: str) -> None:
        self.chat.append(text)

    async def speak(self, text: str) -> None:
        self.spoken.append(text)

    async def stop_recording(self) -> None:
        self.recording_stopped = True

    async def leave(self) -> None:
        self.left = True
        self._left.set()


def _stamped(event: TransportEvent, now: float) -> TransportEvent:
    if isinstance(event, Utterance):
        return Utterance(event.speaker_id, event.speaker_name, event.text, now, event.is_rep)
    if isinstance(event, ChatPost):
        return ChatPost(event.sender_id, event.sender_name, event.text, now)
    return BotStateChange(event.state, now)
