"""Meeting sessions in the lifecycle (ADR 0038 merge notes): runner, slides hook, stage adapter, commands."""

from __future__ import annotations

import asyncio
import json
from pathlib import Path
from typing import Any
from uuid import UUID

import pytest
import respx

from demo_agent import contracts as c
from demo_agent.contracts.models import (
    AssignSession,
    EndReason,
    EventActor,
    MeetingBotState,
    MeetingCommand,
    MeetingCommandKind,
    MeetingCommandSource,
)
from demo_agent.knowledge.deck_client import Deck, FakeDeckClient, Slide
from demo_agent.meeting.events import BotStateChange, Utterance
from demo_agent.meeting.fake_transport import FakeMeetingTransport, Scripted
from demo_agent.meeting.mode import MeetingLimits, Presence
from demo_agent.meeting.participants import MemoryParticipantSink
from demo_agent.meeting.stage import PersonaMessage, PresenceMessage, TopicStagePublisher
from demo_agent.meeting.transport_ws import Speaker
from demo_agent.providers.llm import FakeLlmProvider, LlmResponse, ToolCall
from demo_agent.session.brain import BrainSettings
from demo_agent.session.bus import MAX_COMMAND_BYTES, parse_meeting_command
from demo_agent.session.context import SessionContext
from demo_agent.session.live import SessionSignals
from demo_agent.session.live_agent import AgentSetup, LiveAgent, LiveSettings, Providers, start_live_agent
from demo_agent.session.meeting_runner import (
    MeetingParts,
    MeetingRunner,
    RoomRunner,
    meeting_persona,
    narration_turn,
)
from demo_agent.session.recovery import IdleTracker
from demo_agent.tools.base import ToolContext
from demo_agent.tools.dispatcher import ToolDispatcher
from demo_agent.tools.present_slides import PresentSlides, SlidePresenter
from tests.unit.brain_fakes import FakeBrowser
from tests.unit.conftest import assignment_dict, context_dict
from tests.unit.live_fakes import FakeData, FakeRecorder, FakeVoice, live_rig, screen

DECK_ID = UUID("0193c712-0000-7000-8000-00000000d001")
BOT_ID = "0193c712-0000-7000-8000-0000000000b0"
MEETING = {
    "meeting_bot_id": BOT_ID,
    "platform": "zoom",
    "bot_name": "Eva",
    "stage_url": "https://stage.test/s",
    "transport_ws_url": "wss://relay.test/ws",
}


def say(text: str) -> LlmResponse:
    return LlmResponse(text=text, tool_calls=(), model="m")


def deck(count: int = 3) -> Deck:
    return Deck(
        id=DECK_ID,
        title="Pitch",
        slide_count=count,
        slides=tuple(
            Slide(slide_index=i, title=f"S{i + 1}", text=f"Body {i + 1}", image_url=f"/v1/slides/t{i}")
            for i in range(count)
        ),
    )


def meeting_assignment() -> AssignSession:
    return AssignSession.model_validate(assignment_dict(channel="meeting", meeting=MEETING))


def meeting_context(slides: tuple[int, int] | None = None) -> SessionContext:
    ctx = context_dict()
    ctx["session"]["channel"] = "meeting"
    if slides is not None:
        ctx["persona"]["meeting_slides"] = {
            "deck_id": str(DECK_ID),
            "from_slide": slides[0],
            "to_slide": slides[1],
        }
    return SessionContext.model_validate(ctx)


class FakeRoom:
    """The stage room runner: hosts a real live agent (fake LLM and voice), records data messages."""

    def __init__(self, llm: FakeLlmProvider, voice: FakeVoice | None = None) -> None:
        self.signals = SessionSignals()
        self.idle = IdleTracker()
        self.agent: LiveAgent | None = None
        self.llm = llm
        self.voice = voice or FakeVoice()
        self.published: list[tuple[str, dict[str, Any]]] = []
        self.said: list[str] = []
        self.joined: Any = None
        self.left = False
        self.setup: AgentSetup | None = None

    async def join(self, page: Any) -> None:
        self.joined = page

    async def start_agent(self, setup: AgentSetup) -> None:
        self.setup = setup
        voice = self.voice

        async def factory(listener: Any) -> FakeVoice:
            voice.listener = listener
            return voice

        self.agent = await start_live_agent(
            setup,
            LiveSettings(brain=BrainSettings("fast/m", "strong/m", (), max_steps=4), filler_after_s=30),
            Providers(llm=self.llm, voice=factory),
            data=FakeData(),
            request_end=self.signals.request_end,
        )

    async def say(self, text: str) -> None:
        self.said.append(text)
        if self.agent is not None:
            await self.agent.say(text)

    async def publish(self, topic: str, payload: bytes) -> None:
        self.published.append((topic, json.loads(payload)))

    async def leave(self) -> None:
        self.left = True
        if self.agent is not None:
            await self.agent.aclose()


class Subscriptions:
    def __init__(self) -> None:
        self.handler: Any = None
        self.session_id: UUID | None = None
        self.cancelled = False

    async def subscribe(self, session_id: UUID, handler: Any) -> Any:
        self.session_id, self.handler = session_id, handler

        async def cancel() -> None:
            self.cancelled = True

        return cancel


def rig(
    script: list[Scripted],
    llm: FakeLlmProvider,
    *,
    slides: tuple[int, int] | None = None,
    voice: FakeVoice | None = None,
) -> tuple[MeetingRunner, FakeRoom, FakeMeetingTransport, Subscriptions, FakeRecorder]:
    room = FakeRoom(llm, voice)
    transport = FakeMeetingTransport(script, bot_participant_id=BOT_ID)
    subs = Subscriptions()
    speakers: list[Speaker] = []

    def make_transport(speaker: Speaker) -> FakeMeetingTransport:
        speakers.append(speaker)
        return transport

    def presenter(r: RoomRunner) -> SlidePresenter:
        return SlidePresenter(FakeDeckClient((deck(),)), r)

    parts = MeetingParts(
        transport=make_transport,
        presenter=presenter,
        participants=MemoryParticipantSink(),
        subscribe_commands=subs.subscribe,
        limits=MeetingLimits(tick_s=None),
    )
    runner = MeetingRunner(room, meeting_assignment(), meeting_context(slides), parts)
    return runner, room, transport, subs, FakeRecorder()


async def start(runner: MeetingRunner, room: FakeRoom, recorder: FakeRecorder) -> None:
    await runner.join("page")
    context = meeting_context()
    await runner.start_agent(
        AgentSetup(
            assignment=meeting_assignment(),
            context=context,
            product_map=context.product_map(),
            browser=FakeBrowser(screen()),
            record=recorder,
        )
    )


async def wait_for(check: Any, timeout_s: float = 5.0) -> None:
    async def poll() -> None:
        while not check():  # noqa: ASYNC110 - polls state owned by the code under test
            await asyncio.sleep(0.01)

    await asyncio.wait_for(poll(), timeout_s)


IN_CALL = Scripted(0, BotStateChange(MeetingBotState.in_call))


def host(text: str, after_s: float = 0.05) -> Scripted:
    return Scripted(after_s, Utterance("p1", "Priya", text, is_rep=True, duration_ms=900))


# ----- adapters and hooks -----


async def test_topic_stage_publisher_sends_typed_messages_as_stage_json() -> None:
    sent: list[tuple[str, bytes]] = []

    class Raw:
        async def publish(self, topic: str, payload: bytes) -> None:
            sent.append((topic, payload))

    await TopicStagePublisher(Raw()).publish(PresenceMessage(state="paused"))
    assert sent == [("stage", b'{"type":"presence","state":"paused"}')]


async def test_dispatcher_serves_present_slides_only_when_the_session_registers_it() -> None:
    room = FakeRoom(FakeLlmProvider(script=[]))
    presenter = SlidePresenter(FakeDeckClient((deck(),)), room)
    ctx = ToolContext(browser=FakeBrowser(screen()), emit=lambda *_: None)
    call = ToolCall(id="1", name="present_slides", arguments={"deck_id": str(DECK_ID), "slide_index": 0})
    plain = await ToolDispatcher(ctx, "meeting").execute(call)
    assert not plain.ok and plain.error_code is c.ErrorCode.NOT_AVAILABLE_IN_CHANNEL
    hooked = ToolDispatcher(ctx, "meeting", extra_handlers={"present_slides": PresentSlides(presenter)})  # type: ignore[dict-item]
    result = await hooked.execute(call)
    assert result.ok and room.published[0][1]["type"] == "slide"
    widget = ToolDispatcher(ctx, "widget", extra_handlers={"present_slides": PresentSlides(presenter)})  # type: ignore[dict-item]
    assert (await widget.execute(call)).error_code is c.ErrorCode.NOT_AVAILABLE_IN_CHANNEL


def test_meeting_persona_prefers_the_bot_name_and_narration_keeps_slide_text_untrusted() -> None:
    persona = meeting_persona(meeting_assignment().meeting, meeting_context())  # type: ignore[arg-type]
    assert (persona.name, persona.tenant, persona.product) == ("Eva", "Fixture Co", "Fixture App")
    result = c.ToolResult(
        ok=True,
        message="Showing slide 1 of 3.",
        page_changed=False,
        duration_ms=1,
        data={"narration_source": "<untrusted_doc>Body</untrusted_doc>"},
    )
    text = narration_turn(result)
    assert "Showing slide 1 of 3." in text and text.endswith("<untrusted_doc>Body</untrusted_doc>")
    assert "<untrusted_doc>" not in narration_turn(result.model_copy(update={"data": None}))


def test_runner_needs_a_meeting_assignment() -> None:
    with pytest.raises(ValueError, match="meeting"):
        MeetingRunner(
            FakeRoom(FakeLlmProvider(script=[])),
            AssignSession.model_validate(assignment_dict()),
            meeting_context(),
            MeetingParts(transport=lambda _s: FakeMeetingTransport([])),
        )


def test_meeting_commands_from_the_bus_are_validated() -> None:
    body = MeetingCommand(
        message_id=UUID("0193c712-0000-7000-8000-0000000000c1"),
        sent_at="2026-12-16T10:00:00Z",
        schema_version=1,
        command=MeetingCommandKind.pause,
        by=MeetingCommandSource.api,
    ).model_dump_json()
    parsed = parse_meeting_command(body.encode())
    assert parsed is not None and parsed.command is MeetingCommandKind.pause
    assert parse_meeting_command(b"{}") is None
    assert parse_meeting_command(b" " * (MAX_COMMAND_BYTES + 1)) is None


# ----- the runner end to end -----


async def test_meeting_session_answers_when_addressed_and_ends_on_leave() -> None:
    llm = FakeLlmProvider(script=[say("Here are the sales reports.")])
    script = [
        IN_CALL,
        host("Eva, show me the sales reports please"),
        Scripted(0.6, Utterance("p2", "Raj", "I think we should look at the budget later")),
        host("Eva, leave", after_s=0.6),
    ]
    runner, room, transport, subs, recorder = rig(script, llm)
    await start(runner, room, recorder)
    assert room.joined == "page" and subs.session_id == meeting_assignment().session_id
    setup = room.setup
    assert setup is not None and setup.meeting is runner.mode and "present_slides" in setup.extra_tools
    await wait_for(lambda: runner.signals.requested is not None)
    assert runner.signals.requested is EndReason.buyer_done
    assert room.setup is not None and 0 < room.setup.usage.meeting_minutes < 1
    assert transport.left and transport.chat and "Eva" in transport.chat[0]  # disclosure first
    assert ("stage", PersonaMessage(name="Eva").model_dump()) in room.published
    assert "Here are the sales reports." in room.voice.texts()
    # Every participant utterance is recorded once, by meeting mode, with the provider id.
    finals = [e for e in recorder.of("utterance.final") if e.actor is EventActor.participant]
    assert [e.payload["participant_id"] for e in finals] == ["p1", "p2", "p1"]
    assert finals[0].payload["duration_ms"] == 900
    assert not [e for e in recorder.of("utterance.final") if e.actor is EventActor.visitor]
    assert len(recorder.of("meeting.command")) == 1
    tools = {spec.name for _, _, specs in llm.requests for spec in specs}
    assert {"present_slides", "send_meeting_chat", "leave_meeting"} <= tools
    await runner.leave()
    assert room.left and subs.cancelled


async def test_control_plane_commands_and_say_are_gated_by_meeting_mode() -> None:
    llm = FakeLlmProvider(script=[])
    runner, room, transport, subs, recorder = rig([IN_CALL, Scripted(30, host("Eva, leave").event)], llm)
    await runner.say("before the agent")  # no meeting yet: straight to the room
    assert room.said == ["before the agent"]
    await start(runner, room, recorder)
    mode = runner.mode
    assert mode is not None
    await wait_for(lambda: mode.state.joined_at is not None)
    command = MeetingCommand(
        message_id=UUID("0193c712-0000-7000-8000-0000000000c2"),
        sent_at="2026-12-16T10:00:00Z",
        schema_version=1,
        command=MeetingCommandKind.pause,
        by=MeetingCommandSource.api,
    )
    await subs.handler(command)
    assert mode.state.presence is Presence.paused
    assert ("stage", PresenceMessage(state="paused").model_dump()) in room.published
    spoken = list(transport.spoken)
    await runner.say("Are you still there?")  # paused: meeting mode stays silent
    assert transport.spoken == spoken
    await asyncio.wait_for(runner.leave(), 5)  # the session ends from outside: leave the call, then the room
    assert transport.left and room.left and subs.cancelled
    assert runner.signals.requested is EndReason.meeting_ended


async def test_opening_slides_run_after_the_disclosure_and_return_to_the_product() -> None:
    llm = FakeLlmProvider(script=[say("This is our first slide."), say("And the second one.")])
    script = [IN_CALL, host("Okay everyone, let us begin"), Scripted(1.5, host("Eva, leave").event)]
    runner, room, _transport, _subs, recorder = rig(script, llm, slides=(1, 2))
    await start(runner, room, recorder)
    await wait_for(lambda: runner.signals.requested is not None)
    slides = [m for t, m in room.published if t == "stage" and m["type"] == "slide"]
    assert [m["slide_index"] for m in slides] == [0, 1, -1]
    assert room.voice.texts()[-2:] != [] and "This is our first slide." in room.voice.texts()
    turns = [msgs[-1].content for _, msgs, _ in llm.requests if msgs]
    assert any("Opening slides" in t and "<untrusted_doc>" in t for t in turns)
    await runner.leave()


async def test_a_pause_cancels_agent_initiated_talk_at_once() -> None:
    llm = FakeLlmProvider(script=[])
    runner, room, _transport, _subs, recorder = rig([IN_CALL, Scripted(30, host("x").event)], llm)
    await start(runner, room, recorder)
    mode = runner.mode
    assert mode is not None
    await wait_for(lambda: mode.state.joined_at is not None)
    talk = asyncio.create_task(mode.speak_turn(lambda: asyncio.sleep(10)))
    await wait_for(lambda: mode.answering)
    assert not mode.free_to_present
    loop = asyncio.get_running_loop()
    began = loop.time()
    await mode.apply_command(MeetingCommandKind.pause, MeetingCommandSource.voice)
    assert await talk is False and loop.time() - began < 1.0
    assert await mode.speak_turn(lambda: asyncio.sleep(0)) is False  # paused: no agent-initiated talk
    await runner.leave()


# ----- conversation in meetings -----


async def test_meeting_conversation_ignores_room_audio_and_answer_is_cancellable() -> None:
    voice = FakeVoice(auto_play=False)
    llm = FakeLlmProvider(script=[say("A long answer about reports.")])
    r = await live_rig(llm, voice=voice, channel="meeting")
    conversation = r.conversation
    conversation.on_user_turn("someone in the stage room")
    await asyncio.sleep(0.05)
    assert conversation._turn is None and not llm.requests
    answer = asyncio.create_task(conversation.answer("Priya: show me reports"))
    await wait_for(lambda: bool(voice.said))
    answer.cancel()
    with pytest.raises(asyncio.CancelledError):
        await answer
    turn = conversation._turn
    assert turn is not None and turn.cut and voice.stops >= 1
    assert not [e for e in r.recorder.of("utterance.final") if e.actor is EventActor.visitor]
    await r.agent.aclose()


async def test_answer_returns_quietly_when_a_newer_turn_replaces_it() -> None:
    voice = FakeVoice(auto_play=False)
    llm = FakeLlmProvider(script=[say("First answer."), say("Second answer.")])
    r = await live_rig(llm, voice=voice, channel="meeting")
    first = asyncio.create_task(r.conversation.answer("Priya: first"))
    await wait_for(lambda: bool(voice.said))
    voice.auto_play = True
    await r.conversation.answer("Raj: second")
    assert await first is None
    await r.agent.aclose()


# ----- lifecycle: readability for meeting sessions -----


@respx.mock
async def test_lifecycle_applies_meeting_readability(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    from tests.unit.test_lifecycle import AgentRunner, make, mock_context, run_with

    zooms: list[int] = []

    async def fake_zoom(page: Any, percent: int) -> None:
        zooms.append(percent)

    monkeypatch.setattr("demo_agent.meeting.readability.apply_zoom", fake_zoom)
    mock_context()
    runner = AgentRunner()
    h = make(tmp_path, monkeypatch, runner=runner)
    assert await run_with(h, meeting_assignment()) == 0
    executor = runner.setup.browser
    assert zooms == [125]
    assert (executor._cursor_scale, executor._highlight_font_px, executor._after_change_ms) == (1.3, 20, 400)


@respx.mock
async def test_lifecycle_keeps_widget_readability(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    from tests.unit.test_lifecycle import AgentRunner, make, mock_context, run_with

    zooms: list[int] = []

    async def fake_zoom(page: Any, percent: int) -> None:
        zooms.append(percent)

    monkeypatch.setattr("demo_agent.meeting.readability.apply_zoom", fake_zoom)
    mock_context()
    runner = AgentRunner()
    h = make(tmp_path, monkeypatch, runner=runner)
    assert await run_with(h, assignment) == 0
    executor = runner.setup.browser
    assert zooms == [] and (executor._cursor_scale, executor._highlight_font_px) == (1.0, None)
