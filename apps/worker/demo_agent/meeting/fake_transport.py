"""A scripted meeting for tests and offline replays (hard rule 11: every provider has a fake)."""

from __future__ import annotations

import asyncio
import contextlib
import time
from collections.abc import AsyncIterator, Sequence
from dataclasses import dataclass

from demo_agent.meeting.events import TransportEvent, stamped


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
        self.outputs: list[str] = []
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
            yield stamped(item.event, self._now())

    async def send_chat(self, text: str) -> None:
        self.chat.append(text)

    async def speak(self, text: str) -> None:
        self.spoken.append(text)

    async def stop_recording(self) -> None:
        self.recording_stopped = True

    async def switch_output(self, mode: str) -> None:
        self.outputs.append(mode)

    async def leave(self) -> None:
        self.left = True
        self._left.set()
