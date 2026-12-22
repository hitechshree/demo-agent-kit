"""Task 2.7: meeting scenarios on the fake transport that the task 2.3 tests did not cover end to end.

Lobby timeout, admit (and a re-sent `in_call`), removal by the host in the middle of an answer, stop recording
before the spoken disclosure and twice, the four commands through all three sources within 1 s, and a network
drop with a rejoin through the real websocket client against a fake provider (hard rule 10).

Already covered elsewhere (not repeated here; ADR 0040 has the mapping): wake word, rep handover, people
talking to each other, pause/resume by voice (`spikes/meeting_sim.py` replay, `test_meeting.py`); two speakers
asking at once (`test_second_person_waits_in_the_queue`); participant screenshare
(`test_screenshare_pauses_narration_and_queues_questions`); websocket reconnect and queued actions
(`test_meeting_transport.py`).
"""

from __future__ import annotations

import asyncio
import json
import time
from collections.abc import Callable
from datetime import UTC, datetime
from typing import Any
from uuid import uuid4

from aiohttp import WSMsgType, web

from demo_agent.contracts.models import (
    EndReason,
    MeetingBotState,
    MeetingCommand,
    MeetingCommandKind,
    MeetingCommandSource,
)
from demo_agent.meeting import lines as lines_mod
from demo_agent.meeting.addressed import AddressedDecider
from demo_agent.meeting.disclosure import disclosure_text, spoken_disclosure
from demo_agent.meeting.events import BotStateChange, ChatPost, Participant, ParticipantJoined, Utterance
from demo_agent.meeting.fake_transport import FakeMeetingTransport, Scripted, VirtualClock
from demo_agent.meeting.mode import MeetingMode, MeetingPersona, responder_from_lines
from demo_agent.meeting.transport_ws import WsMeetingTransport
from tests.unit.test_meeting_transport import TOKEN, FakeProvider, _drain, _msg, _p

PERSONA = MeetingPersona(name="Eva", tenant="Fixture Co", product="Fixture Books", aliases=("Ava",))
EN = lines_mod.load("en").replies
COMMAND_DEADLINE_S = 1.0


def utt(who: str, text: str, rep: bool = False) -> Utterance:
    return Utterance(who.lower(), who, text, is_rep=rep)


def state(s: MeetingBotState) -> BotStateChange:
    return BotStateChange(s)


def build(
    script: list[Scripted], *, replies: list[str] | None = None, delay_s: float = 0.0, recorded: bool = True
) -> tuple[MeetingMode, FakeMeetingTransport, list[tuple[str, dict[str, Any]]]]:
    clock = VirtualClock()
    transport = FakeMeetingTransport(script, clock=clock)
    events: list[tuple[str, dict[str, Any]]] = []
    mode = MeetingMode(
        transport,
        PERSONA,
        AddressedDecider(PERSONA.name, PERSONA.aliases, clock=clock),
        responder_from_lines(replies or ["Answer 1.", "Answer 2.", "Answer 3."], delay_s=delay_s),
        recorded=recorded,
        on_event=lambda t, p: events.append((t, p)),
        clock=clock,
    )
    return mode, transport, events


def chat_disclosure(recorded: bool = True) -> str:
    return disclosure_text(PERSONA.name, PERSONA.tenant, PERSONA.product, recorded)


# ---------------------------------------------------------------- lobby, admit, removal


async def test_lobby_timeout_never_speaks_and_ends_as_meeting_ended() -> None:
    """Not admitted: the control plane leaves after WAITING_ROOM_TIMEOUT_MIN; the worker is silent."""
    mode, transport, _ = build(
        [
            Scripted(0, state(MeetingBotState.joining)),
            Scripted(2, state(MeetingBotState.waiting_room)),
            Scripted(30, utt("Tom", "Eva, are you there?")),  # lobby audio must never wake the agent
            Scripted(570, state(MeetingBotState.left)),
        ]
    )
    assert await mode.run() == EndReason.meeting_ended
    assert transport.chat == [] and transport.spoken == []
    assert mode.state.joined_at is None and not mode.state.disclosure_spoken
    assert not transport.left  # the provider ended the bot; the worker did not have to leave


async def test_admit_posts_the_disclosure_once_and_only_after_admission() -> None:
    mode, transport, _ = build(
        [
            Scripted(0, state(MeetingBotState.joining)),
            Scripted(1, state(MeetingBotState.waiting_room)),
            Scripted(40, state(MeetingBotState.in_call)),  # the host admits the bot
            Scripted(0, ParticipantJoined(Participant("priya", "Priya", is_host=True))),
            Scripted(1, state(MeetingBotState.in_call)),  # provider re-sends the state (e.g. after a rejoin)
            Scripted(2, utt("Priya", "Welcome everyone.", rep=True)),
            Scripted(2, utt("Priya", "Eva, can you show us the invoices page?", rep=True)),
            Scripted(5, utt("Priya", "Eva, you can go.", rep=True)),
        ]
    )
    assert await mode.run() == EndReason.buyer_done
    assert transport.chat == [chat_disclosure()]
    assert transport.spoken == [
        spoken_disclosure(PERSONA.name, PERSONA.tenant, True),
        "Answer 1.",
        EN.closing,
    ]


async def test_removed_by_the_host_mid_answer_cancels_it_and_says_nothing_more() -> None:
    mode, transport, events = build(
        [
            Scripted(0, state(MeetingBotState.in_call)),
            Scripted(0, ParticipantJoined(Participant("priya", "Priya", is_host=True))),
            Scripted(0, ParticipantJoined(Participant("tom", "Tom"))),
            Scripted(11, utt("Tom", "Eva, how do refunds work?")),
            Scripted(0, state(MeetingBotState.left)),  # the host removes the bot while it prepares the answer
            Scripted(1, utt("Tom", "Eva, are you still there?")),  # never handled
        ],
        replies=["Refunds answer."],
        delay_s=0.3,
    )
    assert await asyncio.wait_for(mode.run(), timeout=5) == EndReason.removed_from_meeting
    assert "Refunds answer." not in transport.spoken
    assert transport.spoken == [spoken_disclosure(PERSONA.name, PERSONA.tenant, True)]
    assert not transport.left  # removed: there is nothing left to leave
    heard = [p["text"] for t, p in events if t == "utterance.final"]
    assert heard == ["Eva, how do refunds work?"]


# ---------------------------------------------------------------- stop recording


async def test_stop_recording_before_the_spoken_disclosure_changes_what_it_says() -> None:
    mode, transport, events = build(
        [
            Scripted(0, state(MeetingBotState.in_call)),
            Scripted(1, utt("Aisha", "Eva, stop recording please.")),
            Scripted(1, ChatPost("tom", "Tom", "@Eva stop recording")),  # again, by chat
            Scripted(10, utt("Tom", "ok")),  # the 10 s spoken disclosure is due
        ]
    )
    await mode.run()
    assert transport.recording_stopped and not mode.state.recording
    assert transport.chat == [chat_disclosure(), EN.recording_stopped, EN.not_recording]
    assert transport.spoken == [spoken_disclosure(PERSONA.name, PERSONA.tenant, False)]
    commands = [(p["command"], p["by"]) for t, p in events if t == "meeting.command"]
    assert commands == [("stop_recording", "voice"), ("stop_recording", "chat")]


# ---------------------------------------------------------------- commands from every source within 1 s


async def test_every_command_from_every_source_applies_within_one_second() -> None:
    """Pause, resume, stop recording and leave by voice, chat and the control plane, during a slow answer."""
    durations: list[float] = []
    for source in MeetingCommandSource:
        for command in MeetingCommandKind:
            durations.append(await _command_latency_s(source, command))
    assert len(durations) == len(MeetingCommandSource) * len(MeetingCommandKind)
    assert max(durations) < COMMAND_DEADLINE_S


async def _command_latency_s(source: MeetingCommandSource, command: MeetingCommandKind) -> float:
    phrase = {
        MeetingCommandKind.pause: "Eva, pause.",
        MeetingCommandKind.resume: "Eva, you can continue.",
        MeetingCommandKind.stop_recording: "Eva, stop recording.",
        MeetingCommandKind.leave: "Eva, you can leave.",
    }[command]
    script = [
        Scripted(0, state(MeetingBotState.in_call)),
        Scripted(0, utt("Tom", "Eva, how do refunds work?")),
    ]
    if source is MeetingCommandSource.voice:
        script.append(Scripted(0.1, utt("Priya", phrase, rep=True)))
    elif source is MeetingCommandSource.chat:
        script.append(Scripted(0.1, ChatPost("priya", "Priya", phrase)))
    transport = FakeMeetingTransport(script)  # real time: the answer really takes 2 s
    mode = MeetingMode(
        transport,
        PERSONA,
        AddressedDecider(PERSONA.name, PERSONA.aliases),
        responder_from_lines(["Slow answer."], delay_s=2.0),
    )
    run = asyncio.ensure_future(mode.run())
    if source is MeetingCommandSource.api:
        await asyncio.sleep(0.1)
        started = time.monotonic()
        await mode.handle_command_message(
            MeetingCommand(
                message_id=uuid4(),
                sent_at=datetime.now(UTC),
                schema_version=1,
                command=command,
                by=MeetingCommandSource.api,
            )
        )
    else:
        await _wait_until(lambda: bool(mode.state.commands))
        started = mode.state.commands[0][2]  # monotonic time the command was recognised
    applied = await _wait_applied(mode, transport, command)
    elapsed = applied - started
    if command is not MeetingCommandKind.leave:
        await mode.apply_command(MeetingCommandKind.leave, MeetingCommandSource.api)
    await asyncio.wait_for(run, timeout=5)
    if command in (MeetingCommandKind.pause, MeetingCommandKind.leave):
        assert "Slow answer." not in transport.spoken, (source, command)
    return elapsed


async def _wait_applied(
    mode: MeetingMode, transport: FakeMeetingTransport, command: MeetingCommandKind
) -> float:
    def done() -> bool:
        if command is MeetingCommandKind.pause:
            return mode.state.presence.value == "paused" and not mode.answering
        if command is MeetingCommandKind.stop_recording:
            return transport.recording_stopped
        if command is MeetingCommandKind.leave:
            return transport.left
        return any(c[0] is MeetingCommandKind.resume for c in mode.state.commands)

    await _wait_until(done)
    return time.monotonic()


async def _wait_until(condition: Callable[[], bool], timeout_s: float = 3.0) -> None:
    async with asyncio.timeout(timeout_s):
        while not condition():  # noqa: ASYNC110 - polls state of the code under test, which sets no Event
            await asyncio.sleep(0.005)


# ---------------------------------------------------------------- network drop + rejoin (real ws client)


def _transcript(pid: str, name: str, text: str, host: bool = False) -> str:
    words = [{"text": w} for w in text.split()]
    return _msg("transcript.data", {"participant": _p(pid, name, host), "words": words, "language": "en"})


async def _read_for(ws: web.WebSocketResponse, provider: FakeProvider, seconds: float) -> None:
    """Records the actions the worker sends for `seconds` (then the provider drops the connection)."""
    loop = asyncio.get_running_loop()
    end = loop.time() + seconds
    while (left := end - loop.time()) > 0:
        try:
            msg = await ws.receive(timeout=left)
        except TimeoutError:
            return
        if msg.type != WSMsgType.TEXT:
            return
        provider.actions.append(json.loads(msg.data))


async def test_network_drop_and_rejoin_keeps_the_meeting_going() -> None:
    async def before_drop(ws: web.WebSocketResponse, provider: FakeProvider) -> None:
        await ws.send_str(_msg("bot.state", {"state": "in_call"}, nested=False))
        await ws.send_str(_msg("participant_events.join", {"participant": _p("priya", "Priya", True)}))
        await ws.send_str(_transcript("priya", "Priya", "Eva, show us the invoices page.", host=True))
        await _read_for(ws, provider, 0.5)
        await ws.close()  # network drop

    async def after_rejoin(ws: web.WebSocketResponse, provider: FakeProvider) -> None:
        # The relay reports the state again on a new connection; the disclosure must not be posted twice.
        await ws.send_str(_msg("bot.state", {"state": "in_call"}, nested=False))
        await ws.send_str(_transcript("priya", "Priya", "Eva, pause.", host=True))
        await ws.send_str(_transcript("tom", "Tom", "Eva, what does it cost?"))  # paused: ignored
        await ws.send_str(_transcript("priya", "Priya", "Eva, you can go.", host=True))
        await _drain(ws, provider, until="leave")
        await ws.send_str(_msg("bot.state", {"state": "left"}, nested=False))

    spoken: list[str] = []

    async def speaker(text: str) -> None:
        spoken.append(text)

    async with FakeProvider([before_drop, after_rejoin]) as provider:
        transport = WsMeetingTransport(provider.url, TOKEN, "bot", speaker=speaker, backoff_s=(0.05,))
        mode = MeetingMode(
            transport,
            PERSONA,
            AddressedDecider(PERSONA.name, PERSONA.aliases),
            responder_from_lines(["Here are the invoices.", "Price answer."]),
        )
        reason = await asyncio.wait_for(mode.run(), timeout=10)

    assert reason == EndReason.buyer_done
    assert provider.connections == 2 and transport.connects == 2
    chats = [a["text"] for a in provider.actions if a["action"] == "send_chat"]
    assert chats == [chat_disclosure()]
    assert spoken == [
        spoken_disclosure(PERSONA.name, PERSONA.tenant, True),
        "Here are the invoices.",
        EN.paused,
        EN.closing,
    ]
    assert [a["action"] for a in provider.actions].count("leave") >= 1
