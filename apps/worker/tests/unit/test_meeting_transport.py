"""Task 2.3: the provider websocket client (fake provider server), event parsing and the echo guard."""

from __future__ import annotations

import asyncio
import base64
import json
from collections.abc import AsyncIterator, Awaitable, Callable
from typing import Any

import pytest
from aiohttp import WSMsgType, web
from aiohttp.test_utils import TestServer

from demo_agent.contracts.models import MeetingBotState
from demo_agent.meeting import transport_ws
from demo_agent.meeting.echo import ECHO_TAIL_S, EchoGuard
from demo_agent.meeting.events import (
    AudioFrame,
    BotStateChange,
    ChatPost,
    Participant,
    ParticipantJoined,
    ParticipantLeft,
    ScreenshareChanged,
    Utterance,
    is_own,
    stamped,
)
from demo_agent.meeting.fake_transport import VirtualClock
from demo_agent.meeting.transport_ws import TransportLostError, WsMeetingTransport, parse_event

TOKEN = "worker-jwt-test"


def _msg(event: str, data: dict[str, Any], nested: bool = True) -> str:
    return json.dumps({"event": event, "data": {"data": data} if nested else data})


def _p(pid: Any = 7, name: str = "Priya", host: bool = False, email: str | None = None) -> dict[str, Any]:
    out: dict[str, Any] = {"id": pid, "name": name, "is_host": host}
    if email is not None:
        out["email"] = email
    return out


TRANSCRIPT = _msg(
    "transcript.data",
    {
        "participant": _p(host=True),
        "words": [
            {"text": "Eva,", "start_timestamp": {"relative": 1.0}, "end_timestamp": {"relative": 1.3}},
            {"text": "pause", "start_timestamp": {"relative": 1.4}, "end_timestamp": {"relative": 2.25}},
        ],
        "language": "en",
    },
)


# ---------------------------------------------------------------- parsing


def test_parse_transcript_with_word_timings() -> None:
    event = parse_event(TRANSCRIPT, 5.0)
    assert event == Utterance("7", "Priya", "Eva, pause", 5.0, is_rep=True, duration_ms=1250, language="en")


@pytest.mark.parametrize(
    ("raw", "expected"),
    [
        (_msg("bot.state", {"state": "in_call"}, nested=False), BotStateChange(MeetingBotState.in_call, 1.0)),
        (
            _msg("bot.status_change", {"code": "in_call_recording"}),
            BotStateChange(MeetingBotState.in_call, 1.0),
        ),
        (_msg("bot.status_change", {"code": "call_ended"}), BotStateChange(MeetingBotState.left, 1.0)),
        (_msg("bot.status_change", {"code": "fatal"}), BotStateChange(MeetingBotState.failed, 1.0)),
        (
            _msg("participant_events.join", {"participant": _p(9, "Tom", email=" tom@acme.com ")}),
            ParticipantJoined(Participant("9", "Tom", False, "tom@acme.com"), 1.0),
        ),
        (_msg("participant_events.leave", {"participant": _p(9)}), ParticipantLeft("9", 1.0)),
        (
            _msg("participant_events.chat_message", {"participant": _p(), "data": {"text": " @Eva hi "}}),
            ChatPost("7", "Priya", "@Eva hi", 1.0),
        ),
        (
            _msg("participant_events.screenshare_on", {"participant": _p()}),
            ScreenshareChanged("7", True, 1.0),
        ),
        (
            _msg("participant_events.screenshare_off", {"participant": _p()}),
            ScreenshareChanged("7", False, 1.0),
        ),
        (
            _msg("audio_mixed_raw.data", {"buffer": base64.b64encode(b"\x01\x02").decode()}),
            AudioFrame(None, b"\x01\x02", at=1.0),
        ),
        (
            _msg(
                "audio_separate_raw.data", {"buffer": base64.b64encode(b"\x03").decode(), "participant": _p()}
            ),
            AudioFrame("7", b"\x03", at=1.0),
        ),
    ],
)
def test_parse_event_kinds(raw: str, expected: Any) -> None:
    assert parse_event(raw, 1.0) == expected


@pytest.mark.parametrize(
    "raw",
    [
        "not json",
        "[1, 2]",
        json.dumps({"event": 3}),
        json.dumps({"event": "transcript.data", "data": "x"}),
        _msg("something.else", {"participant": _p()}),
        _msg("bot.state", {"state": "dancing"}),
        _msg("transcript.data", {"participant": _p(), "words": []}),
        _msg("transcript.data", {"words": [{"text": "hi"}]}),  # no participant
        _msg("participant_events.chat_message", {"participant": _p(), "data": {"text": "  "}}),
        _msg("audio_mixed_raw.data", {"buffer": "***"}),
    ],
)
def test_parse_event_ignores_unknown_and_malformed(raw: str) -> None:
    assert parse_event(raw, 1.0) is None


def test_parse_defaults_names_and_drops_bad_emails_and_timings() -> None:
    raw = _msg(
        "transcript.data",
        {
            "participant": {"id": 1, "name": "", "email": "not-an-email"},
            "words": [
                {"text": "hello", "start_timestamp": {"relative": 3}, "end_timestamp": {"relative": 2}}
            ],
        },
    )
    event = parse_event(raw, 1.0)
    assert isinstance(event, Utterance)
    assert event.speaker_name == "Participant" and event.duration_ms is None and event.language is None
    joined = parse_event(_msg("participant_events.join", {"participant": {"id": 2, "email": "x"}}), 1.0)
    assert isinstance(joined, ParticipantJoined) and joined.participant.email is None


def test_is_own_and_stamped() -> None:
    assert is_own(AudioFrame("bot", b""), "bot") and not is_own(AudioFrame(None, b""), "bot")
    assert is_own(ParticipantLeft("bot"), "bot") and is_own(ScreenshareChanged("bot", True), "bot")
    joined = parse_event(_msg("participant_events.join", {"participant": _p("bot")}), 1.0)
    assert joined is not None and is_own(joined, "bot")
    assert stamped(ChatPost("a", "A", "x", 1.0), 9.0).at == 9.0


# ---------------------------------------------------------------- echo guard


def test_echo_guard_drops_own_audio_and_gates_mixed_audio_with_tail() -> None:
    clock = VirtualClock()
    guard = EchoGuard("bot", clock)
    assert not guard.allows(AudioFrame("bot", b"x"))
    assert guard.allows(AudioFrame(None, b"x")) and guard.allows(AudioFrame("tom", b"x"))
    guard.speaking_started()
    assert guard.speaking and guard.gated()
    assert not guard.allows(AudioFrame(None, b"x"))
    assert guard.allows(AudioFrame("tom", b"x"))  # per-participant audio still passes (barge-in)
    guard.speaking_ended()
    clock.advance(ECHO_TAIL_S / 2)
    assert not guard.allows(AudioFrame(None, b"x"))
    clock.advance(ECHO_TAIL_S)
    assert guard.allows(AudioFrame(None, b"x"))
    assert guard.dropped_frames == 3
    guard.speaking_ended()  # unbalanced end is harmless
    assert not guard.speaking


# ---------------------------------------------------------------- websocket client against a fake provider

Handler = Callable[[web.WebSocketResponse, "FakeProvider"], Awaitable[None]]


class FakeProvider:
    """A provider websocket endpoint: runs `handler` per connection and records actions and headers."""

    def __init__(self, handlers: list[Handler]) -> None:
        self.handlers = handlers
        self.connections = 0
        self.actions: list[dict[str, Any]] = []
        self.auth: list[str | None] = []
        self.server: TestServer | None = None

    async def _ws(self, request: web.Request) -> web.StreamResponse:
        self.auth.append(request.headers.get("Authorization"))
        ws = web.WebSocketResponse()
        await ws.prepare(request)
        handler = self.handlers[min(self.connections, len(self.handlers) - 1)]
        self.connections += 1
        await handler(ws, self)
        return ws

    async def __aenter__(self) -> FakeProvider:
        app = web.Application()
        app.router.add_get("/ws", self._ws)
        self.server = TestServer(app, host="127.0.0.1")
        await self.server.start_server()
        return self

    async def __aexit__(self, *_exc: object) -> None:
        assert self.server is not None
        await self.server.close()

    @property
    def url(self) -> str:
        assert self.server is not None
        return str(self.server.make_url("/ws")).replace("http://", "ws://")


async def _drain(ws: web.WebSocketResponse, provider: FakeProvider, until: str | None = None) -> None:
    async for msg in ws:
        if msg.type == WSMsgType.TEXT:
            action = json.loads(msg.data)
            provider.actions.append(action)
            if action.get("action") == until:
                return


async def _collect(transport: WsMeetingTransport, limit: int = 50) -> list[Any]:
    got: list[Any] = []
    events: AsyncIterator[Any] = transport.events()
    async for event in events:
        got.append(event)
        if len(got) >= limit:
            break
    return got


async def test_ws_transport_reconnects_and_delivers_queued_actions() -> None:
    async def first(ws: web.WebSocketResponse, _p: FakeProvider) -> None:
        await ws.send_str(_msg("bot.state", {"state": "in_call"}, nested=False))
        await ws.send_str("garbage")
        await ws.send_bytes(b"\x00")
        msg = await ws.receive()  # the chat sent while handling in_call
        if msg.type == WSMsgType.TEXT:
            _p.actions.append(json.loads(msg.data))
        await ws.close()  # provider drops the connection

    async def second(ws: web.WebSocketResponse, provider: FakeProvider) -> None:
        await ws.send_str(TRANSCRIPT)
        await _drain(ws, provider, until="leave")

    async def third(ws: web.WebSocketResponse, provider: FakeProvider) -> None:
        await _drain(ws, provider, until="leave")

    async with FakeProvider([first, second, third]) as provider:
        transport = WsMeetingTransport(provider.url, TOKEN, "bot", backoff_s=(0.01,))
        got: list[Any] = []
        async for event in transport.events():
            got.append(event)
            if isinstance(event, BotStateChange):
                await transport.send_chat("queued while reconnecting")  # socket closing: may be queued
            if isinstance(event, Utterance):
                await transport.stop_recording()
                await transport.switch_output("camera")
                await transport.leave()
        assert [type(e).__name__ for e in got] == ["BotStateChange", "Utterance"]
        # the relay closing after `leave` is taken as done only after one confirming re-send
        assert provider.connections == 3 and transport.connects == 3
        assert provider.auth == [f"Bearer {TOKEN}"] * 3
        kinds = [a["action"] for a in provider.actions]
        assert kinds[-4:] == ["stop_recording", "switch_output", "leave", "leave"]
        assert {"action": "send_chat", "text": "queued while reconnecting"} in provider.actions
        assert {"action": "switch_output", "mode": "camera"} in provider.actions


async def test_ws_transport_stops_on_terminal_state() -> None:
    async def handler(ws: web.WebSocketResponse, _p: FakeProvider) -> None:
        await ws.send_str(_msg("bot.state", {"state": "in_call"}, nested=False))
        await ws.send_str(_msg("bot.state", {"state": "left"}, nested=False))
        await asyncio.sleep(1)

    async with FakeProvider([handler]) as provider:
        transport = WsMeetingTransport(provider.url, TOKEN, "bot", backoff_s=(0.01,))
        got = await asyncio.wait_for(_collect(transport), timeout=5)
        assert [e.state for e in got] == [MeetingBotState.in_call, MeetingBotState.left]
        assert provider.connections == 1


async def test_ws_leave_while_disconnected_is_sent_after_reconnect() -> None:
    async def first(ws: web.WebSocketResponse, _p: FakeProvider) -> None:
        await ws.send_str(_msg("bot.state", {"state": "in_call"}, nested=False))
        await ws.close()

    async def second(ws: web.WebSocketResponse, provider: FakeProvider) -> None:
        await _drain(ws, provider, until="leave")

    async with FakeProvider([first, second]) as provider:
        transport = WsMeetingTransport(provider.url, TOKEN, "bot", backoff_s=(0.2,))
        async for _event in transport.events():
            await asyncio.sleep(0.05)  # let the provider close the socket first
            await transport.leave()
        assert provider.actions == [{"action": "leave"}]


async def test_ws_leave_without_confirmation_times_out(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(transport_ws, "LEAVE_ACK_S", 0.05)

    async def handler(ws: web.WebSocketResponse, provider: FakeProvider) -> None:
        await ws.send_str(_msg("bot.state", {"state": "in_call"}, nested=False))
        await _drain(ws, provider, until="leave")
        await asyncio.sleep(2)  # never confirms, never closes

    async with FakeProvider([handler]) as provider:
        transport = WsMeetingTransport(provider.url, TOKEN, "bot", backoff_s=(0.01,))
        async for _event in transport.events():
            await transport.leave()
        assert provider.actions == [{"action": "leave"}] and provider.connections == 1


async def test_ws_transport_gives_up_after_consecutive_failures() -> None:
    transport = WsMeetingTransport("ws://127.0.0.1:9/none", TOKEN, "bot", backoff_s=(0.0,), max_failures=2)
    with pytest.raises(TransportLostError):
        await asyncio.wait_for(_collect(transport), timeout=10)


async def test_ws_speak_runs_the_speaker_inside_the_echo_gate() -> None:
    seen: list[bool] = []
    transport = WsMeetingTransport("ws://unused", TOKEN, "bot")

    async def speaker(_text: str) -> None:
        seen.append(transport.echo.speaking)

    await transport.speak("ignored without a speaker")
    transport = WsMeetingTransport("ws://unused", TOKEN, "bot", speaker=speaker)
    await transport.speak("hello")
    assert seen == [True] and not transport.echo.speaking and transport.bot_participant_id == "bot"
