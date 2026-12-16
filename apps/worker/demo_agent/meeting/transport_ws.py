"""Meeting transport: the worker's only view of a meeting (04-worker.md section 12.1; ADRs 0004, 0038).

`WsMeetingTransport` is the real client: it connects to `AssignSession.meeting.transport_ws_url` with the
worker JWT, receives JSON events shaped like Recall.ai's real-time events (`transcript.data`,
`participant_events.*`, `audio_*_raw.data`, plus `bot.state`) and sends actions (`send_chat`,
`stop_recording`, `switch_output`, `leave`) on the same socket. It reconnects with backoff (0.2, 0.5, 1, 2 s;
04-worker.md section 14); actions sent while disconnected are queued and delivered after the reconnect.
The URL and token are never logged (hard rule 12).

Agent speech is not a transport call in the real path: TTS plays into the LiveKit room and the stage page
carries it into the meeting. `speak` runs the injected `Speaker` and tells the echo guard (12.1).
"""

from __future__ import annotations

import asyncio
import base64
import binascii
import contextlib
import json
import time
from collections import deque
from collections.abc import AsyncIterator, Awaitable, Callable, Sequence
from typing import Any, Protocol

import aiohttp
import structlog

from demo_agent.contracts.models import MeetingBotState
from demo_agent.meeting.echo import EchoGuard
from demo_agent.meeting.events import (
    AudioFrame,
    BotStateChange,
    ChatPost,
    Participant,
    ParticipantJoined,
    ParticipantLeft,
    ScreenshareChanged,
    TransportEvent,
    Utterance,
    is_own,
)
from demo_agent.meeting.fake_transport import FakeMeetingTransport, Scripted, VirtualClock

__all__ = [
    "BotStateChange",
    "ChatPost",
    "FakeMeetingTransport",
    "MeetingTransport",
    "Scripted",
    "TransportEvent",
    "TransportLostError",
    "Utterance",
    "VirtualClock",
    "WsMeetingTransport",
    "is_own",
    "parse_event",
]

log = structlog.get_logger(__name__)

BACKOFF_S = (0.2, 0.5, 1.0, 2.0)
MAX_CONSECUTIVE_FAILURES = 10
CONNECT_TIMEOUT_S = 5.0
MAX_OUTBOX = 100
MAX_TEXT = 2000
MAX_NAME = 100
LEAVE_ACK_S = 5.0
MAX_LEAVE_SENDS = 2  # a leave sent into a socket the peer was closing is re-sent once after reconnecting
_LEAVE = json.dumps({"action": "leave"})
TERMINAL_STATES = frozenset({MeetingBotState.left, MeetingBotState.failed})

Speaker = Callable[[str], Awaitable[None]]

# Recall.ai bot status codes -> contract states; the contract's own values are accepted as well.
_STATE_CODES: dict[str, MeetingBotState] = {
    "joining_call": MeetingBotState.joining,
    "in_waiting_room": MeetingBotState.waiting_room,
    "in_call_not_recording": MeetingBotState.in_call,
    "in_call_recording": MeetingBotState.in_call,
    "call_ended": MeetingBotState.left,
    "done": MeetingBotState.left,
    "fatal": MeetingBotState.failed,
    **{s.value: s for s in MeetingBotState},
}


class MeetingTransport(Protocol):
    @property
    def bot_participant_id(self) -> str: ...

    def events(self) -> AsyncIterator[TransportEvent]: ...

    async def send_chat(self, text: str) -> None: ...

    async def speak(self, text: str) -> None: ...

    async def stop_recording(self) -> None:
        """Ask the provider to stop recording the call now."""
        ...

    async def switch_output(self, mode: str) -> None:
        """`screenshare` or `camera` (tool `switch_output`)."""
        ...

    async def leave(self) -> None: ...


class TransportLostError(RuntimeError):
    """The provider socket could not be re-established."""


class WsMeetingTransport:
    def __init__(
        self,
        url: str,
        token: str,
        bot_participant_id: str,
        *,
        speaker: Speaker | None = None,
        echo: EchoGuard | None = None,
        backoff_s: Sequence[float] = BACKOFF_S,
        max_failures: int = MAX_CONSECUTIVE_FAILURES,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._url = url
        self._token = token
        self._bot = bot_participant_id
        self._speaker = speaker
        self.echo = echo or EchoGuard(bot_participant_id, clock)
        self._backoff = tuple(backoff_s) or BACKOFF_S
        self._max_failures = max_failures
        self._clock = clock
        self._ws: aiohttp.ClientWebSocketResponse | None = None
        self._outbox: deque[str] = deque(maxlen=MAX_OUTBOX)
        self._closed = False
        self._leave_pending = False
        self._leave_sends = 0
        self.connects = 0

    @property
    def bot_participant_id(self) -> str:
        return self._bot

    async def events(self) -> AsyncIterator[TransportEvent]:
        async with aiohttp.ClientSession() as http:
            failures = 0
            while not self._closed:
                try:
                    ws = await http.ws_connect(
                        self._url,
                        headers={"Authorization": f"Bearer {self._token}"},
                        timeout=aiohttp.ClientWSTimeout(ws_close=CONNECT_TIMEOUT_S),
                        heartbeat=15.0,
                    )
                except (aiohttp.ClientError, OSError, TimeoutError) as exc:
                    failures += 1
                    log.warning(
                        "meeting.transport_connect_failed", attempt=failures, error=type(exc).__name__
                    )
                    if failures >= self._max_failures:
                        raise TransportLostError("meeting transport unreachable") from exc
                    await asyncio.sleep(self._backoff[min(failures - 1, len(self._backoff) - 1)])
                    continue
                failures = 0
                self.connects += 1
                self._ws = ws
                try:
                    await self._flush()
                    if not self._closed:
                        async for event in self._read(ws):
                            yield event
                finally:
                    self._ws = None
                    with contextlib.suppress(Exception):
                        await ws.close()
                if self._leave_pending and self._leave_sends >= MAX_LEAVE_SENDS:
                    self._closed = True
                if not self._closed:
                    log.info("meeting.transport_reconnecting")
                    await asyncio.sleep(self._backoff[0])

    async def _read(self, ws: aiohttp.ClientWebSocketResponse) -> AsyncIterator[TransportEvent]:
        """Events until the socket ends, a terminal state arrives, or a sent `leave` gets no answer in time."""
        while True:
            timeout = LEAVE_ACK_S if self._leave_pending else None
            try:
                msg = await ws.receive(timeout=timeout)
            except TimeoutError:
                self._closed = True  # the provider never confirmed the leave; stop waiting
                return
            if msg.type in (aiohttp.WSMsgType.CLOSE, aiohttp.WSMsgType.CLOSED, aiohttp.WSMsgType.ERROR):
                return
            if msg.type != aiohttp.WSMsgType.TEXT:
                continue
            event = parse_event(msg.data, self._clock())
            if event is None:
                continue
            if isinstance(event, BotStateChange) and event.state in TERMINAL_STATES:
                self._closed = True
                yield event
                return
            yield event
            if self._closed:
                return

    async def _flush(self) -> None:
        if self._leave_pending and _LEAVE not in self._outbox and self._leave_sends < MAX_LEAVE_SENDS:
            self._outbox.append(_LEAVE)  # the last `leave` may have gone into a socket the peer had closed
        while self._outbox and self._ws is not None:
            body = self._outbox[0]
            await self._ws.send_str(body)
            self._outbox.popleft()
            self._leave_sends += body == _LEAVE

    async def _send(self, action: str, **fields: Any) -> bool:
        body = _LEAVE if action == "leave" else json.dumps({"action": action, **fields}, ensure_ascii=False)
        if self._ws is not None and not self._ws.closed:
            try:
                await self._ws.send_str(body)
                self._leave_sends += body == _LEAVE
                return True
            except (aiohttp.ClientError, ConnectionError, RuntimeError):
                log.warning("meeting.transport_send_failed", action=action)
        self._outbox.append(body)
        return False

    async def send_chat(self, text: str) -> None:
        await self._send("send_chat", text=text[:MAX_TEXT])

    async def stop_recording(self) -> None:
        await self._send("stop_recording")

    async def switch_output(self, mode: str) -> None:
        await self._send("switch_output", mode=mode)

    async def speak(self, text: str) -> None:
        if self._speaker is None:
            return
        self.echo.speaking_started()
        try:
            await self._speaker(text)
        finally:
            self.echo.speaking_ended()

    async def leave(self) -> None:
        """Ask the provider to remove the bot. The leave is re-sent after a reconnect until the provider
        confirms (terminal bot state) or stays silent for `LEAVE_ACK_S`; then the transport closes."""
        self._leave_pending = True
        await self._send("leave")

# ---------------------------------------------------------------------------------------------- parsing


def parse_event(raw: str, now: float) -> TransportEvent | None:
    """One provider message -> event, or None when it is unknown or malformed (never raises)."""
    try:
        msg = json.loads(raw)
    except ValueError:
        return None
    if not isinstance(msg, dict) or not isinstance(msg.get("event"), str):
        return None
    data = msg.get("data")
    inner = data.get("data") if isinstance(data, dict) and isinstance(data.get("data"), dict) else data
    if not isinstance(inner, dict):
        return None
    try:
        return _PARSERS.get(msg["event"], _unknown)(inner, now)
    except (KeyError, TypeError, ValueError, binascii.Error):
        return None


def _unknown(_inner: dict[str, Any], _now: float) -> None:
    return None


def _participant(inner: dict[str, Any]) -> Participant:
    p = inner["participant"]
    email = p.get("email")
    return Participant(
        participant_id=str(p["id"]),
        name=(str(p.get("name") or "").strip() or "Participant")[:MAX_NAME],
        is_host=p.get("is_host") is True,
        email=email.strip() if isinstance(email, str) and "@" in email else None,
    )


def _state(inner: dict[str, Any], now: float) -> BotStateChange | None:
    code = inner.get("state") or inner.get("code")
    state = _STATE_CODES.get(str(code))
    return None if state is None else BotStateChange(state, now)


def _transcript(inner: dict[str, Any], now: float) -> Utterance | None:
    p = _participant(inner)
    words = [w for w in inner.get("words") or [] if isinstance(w, dict)]
    text = " ".join(str(w.get("text", "")).strip() for w in words).strip() or str(inner.get("text") or "")
    if not text.strip():
        return None
    language = inner.get("language")
    return Utterance(
        p.participant_id,
        p.name,
        text[:MAX_TEXT],
        now,
        is_rep=p.is_host,
        duration_ms=_duration_ms(words),
        language=language if isinstance(language, str) else None,
    )


def _relative(stamp: Any) -> float | None:
    value = stamp.get("relative") if isinstance(stamp, dict) else stamp
    return float(value) if isinstance(value, int | float) and not isinstance(value, bool) else None


def _duration_ms(words: list[dict[str, Any]]) -> int | None:
    if not words:
        return None
    start, end = _relative(words[0].get("start_timestamp")), _relative(words[-1].get("end_timestamp"))
    if start is None or end is None or end < start:
        return None
    return round((end - start) * 1000)


def _chat(inner: dict[str, Any], now: float) -> ChatPost | None:
    p = _participant(inner)
    nested = inner.get("data")
    body: dict[str, Any] = nested if isinstance(nested, dict) else inner
    text = str(body.get("text") or "").strip()
    return ChatPost(p.participant_id, p.name, text[:MAX_TEXT], now) if text else None


def _audio(inner: dict[str, Any], now: float) -> AudioFrame:
    pid = str(inner["participant"]["id"]) if isinstance(inner.get("participant"), dict) else None
    return AudioFrame(pid, base64.b64decode(str(inner["buffer"]), validate=True), at=now)


_PARSERS: dict[str, Callable[[dict[str, Any], float], TransportEvent | None]] = {
    "bot.state": _state,
    "bot.status_change": _state,
    "transcript.data": _transcript,
    "participant_events.join": lambda i, now: ParticipantJoined(_participant(i), now),
    "participant_events.leave": lambda i, now: ParticipantLeft(_participant(i).participant_id, now),
    "participant_events.chat_message": _chat,
    "participant_events.screenshare_on": lambda i, now: ScreenshareChanged(
        _participant(i).participant_id, True, now
    ),
    "participant_events.screenshare_off": lambda i, now: ScreenshareChanged(
        _participant(i).participant_id, False, now
    ),
    "audio_mixed_raw.data": _audio,
    "audio_separate_raw.data": _audio,
}
