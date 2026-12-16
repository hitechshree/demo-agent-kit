"""The `live` phase: watch the session until it must end, and the LiveKit media for it.

`watch_session` is the end-condition loop (buyer left, end requested, max duration, idle) and is pure asyncio.
`LiveKitRunner` joins the room with the agent token, publishes the `product` screen track and feeds the watch.
The agent brain and voice attach to the runner in tasks 1.6 and 1.7 (`on_chat`).
"""

from __future__ import annotations

import asyncio
import contextlib
import time
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field

import structlog

from demo_agent.contracts.models import EndReason
from demo_agent.session.recovery import IdleAction, IdleTracker

log = structlog.get_logger(__name__)

IDLE_PROMPT_LINE = "Still there? I can show you something else whenever you're ready."
CLOSING_LINE = "Thanks for your time today. Goodbye!"
WATCH_TICK_S = 1.0
VISITOR_PREFIX = "visitor"


@dataclass
class SessionSignals:
    """Set by the media layer and commands; read by `watch_session`."""

    buyer_left: asyncio.Event = field(default_factory=asyncio.Event)
    buyer_joined: asyncio.Event = field(default_factory=asyncio.Event)
    requested: EndReason | None = None
    wake: asyncio.Event = field(default_factory=asyncio.Event)

    def request_end(self, reason: EndReason) -> None:
        if self.requested is None:
            self.requested = reason
        self.wake.set()

    def left(self) -> None:
        self.buyer_left.set()
        self.wake.set()


async def watch_session(
    signals: SessionSignals,
    max_minutes: int,
    idle: IdleTracker,
    prompt: Callable[[str], Awaitable[None]],
    clock: Callable[[], float] = time.monotonic,
    tick_s: float = WATCH_TICK_S,
) -> EndReason:
    """Returns why the session ends; checks every `tick_s` and whenever a signal wakes it."""
    deadline = clock() + max_minutes * 60
    while True:
        if signals.requested is not None:
            return signals.requested
        if signals.buyer_left.is_set():
            return EndReason.buyer_left
        if clock() >= deadline:
            return EndReason.max_duration
        action = idle.check()
        if action is IdleAction.END:
            return EndReason.idle
        if action is IdleAction.PROMPT:
            await prompt(IDLE_PROMPT_LINE)
        signals.wake.clear()
        with contextlib.suppress(TimeoutError):
            await asyncio.wait_for(signals.wake.wait(), tick_s)


class LiveKitRunner:  # pragma: no cover - needs a LiveKit server; covered by the in-room check (HUMAN-TODO)
    """Room membership and the product screen for one session."""

    def __init__(
        self,
        url: str,
        token: str,
        width: int,
        height: int,
        fps: int,
        on_chat: Callable[[str], None] | None = None,
        idle: IdleTracker | None = None,
    ) -> None:
        self._url = url
        self._token = token
        self._size = (width, height)
        self._fps = fps
        self._on_chat = on_chat
        self._room: object | None = None
        self._track: object | None = None
        self._tasks: list[asyncio.Task[None]] = []
        self.signals = SessionSignals()
        self.idle = idle or IdleTracker()

    async def join(self, page: object) -> None:
        from livekit import rtc

        from demo_agent.browser.screencast import CdpScreencast, ScreenPublisher, publish_product_track

        room = rtc.Room()

        @room.on("participant_connected")
        def _joined(participant: rtc.RemoteParticipant) -> None:
            if participant.identity.startswith(VISITOR_PREFIX):
                self.signals.buyer_joined.set()
                self.idle.activity()

        @room.on("participant_disconnected")
        def _left(participant: rtc.RemoteParticipant) -> None:
            if participant.identity.startswith(VISITOR_PREFIX):
                self.signals.left()

        @room.on("data_received")
        def _data(packet: rtc.DataPacket) -> None:
            self.idle.activity()
            if packet.topic == "chat" and self._on_chat is not None:
                self._on_chat(packet.data.decode("utf-8", errors="replace")[:2000])

        await room.connect(self._url, self._token)
        self._room = room
        track = await publish_product_track(room, *self._size, self._fps)
        self._track = track
        source = CdpScreencast(page, max_width=self._size[0], max_height=self._size[1])  # type: ignore[arg-type]
        await source.start()
        publisher = ScreenPublisher(track.source, self._fps)
        self._tasks.append(asyncio.create_task(publisher.run(source.frames())))
        if any(p.identity.startswith(VISITOR_PREFIX) for p in room.remote_participants.values()):
            self.signals.buyer_joined.set()

    async def say(self, text: str) -> None:
        """Captions until the voice pipeline (task 1.7) speaks them."""
        from livekit import rtc

        if isinstance(self._room, rtc.Room):
            with contextlib.suppress(Exception):
                await self._room.local_participant.publish_data(text.encode("utf-8"), topic="captions")

    async def publish(self, topic: str, payload: bytes) -> None:
        """Reliable data message to the room (e.g. `stage` slide commands, ADR 0032); raises if not joined."""
        from livekit import rtc

        if not isinstance(self._room, rtc.Room):
            raise RuntimeError("not connected to the room")
        await self._room.local_participant.publish_data(payload, reliable=True, topic=topic)

    async def leave(self) -> None:
        from livekit import rtc

        for task in self._tasks:
            task.cancel()
        for task in self._tasks:
            with contextlib.suppress(asyncio.CancelledError, Exception):
                await task
        if isinstance(self._room, rtc.Room):
            if self._track is not None:
                with contextlib.suppress(Exception):
                    await self._track.aclose(self._room)  # type: ignore[attr-defined]
            with contextlib.suppress(Exception):
                await self._room.disconnect()
