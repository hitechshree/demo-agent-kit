"""Task 2.3: localised commands and disclosure, screenshare pause, caps, leave-when-alone, meeting tools."""

from __future__ import annotations

import asyncio
from typing import Any

import pytest

from demo_agent.agent.speech_filter import SpeechFilter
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
from demo_agent.meeting.chat import chat_guard, strip_markdown, vet_chat
from demo_agent.meeting.commands import match_command
from demo_agent.meeting.disclosure import disclosure_text, spoken_disclosure
from demo_agent.meeting.events import (
    AudioFrame,
    BotStateChange,
    ChatPost,
    Participant,
    ParticipantJoined,
    ParticipantLeft,
    ScreenshareChanged,
    Utterance,
)
from demo_agent.meeting.fake_transport import FakeMeetingTransport, Scripted, VirtualClock
from demo_agent.meeting.mode import (
    CLOSING_LINE,
    MeetingLimits,
    MeetingMode,
    MeetingPersona,
    MeetingServices,
    Presence,
    agent_responder,
    responder_from_lines,
)
from demo_agent.meeting.participants import MemoryParticipantSink, ParticipantSync, ParticipantTracker
from demo_agent.meeting.questions import Question, QuestionQueue
from demo_agent.meeting.readability import apply_zoom, for_channel, zoom_script
from demo_agent.meeting.stage import (
    DataChannelStagePublisher,
    MemoryStagePublisher,
    PersonaMessage,
    PresenceMessage,
)
from demo_agent.meeting.text import tokens
from demo_agent.providers.llm import ToolCall
from demo_agent.tools.base import ToolContext
from demo_agent.tools.dispatcher import ToolDispatcher

PERSONA = MeetingPersona(name="Eva", tenant="Fixture Co", product="Fixture Books", aliases=("Ava",))
EN = lines_mod.load("en").replies
IN_CALL = Scripted(0, BotStateChange(MeetingBotState.in_call))


def utt(who: str, text: str, rep: bool = False) -> Utterance:
    return Utterance(who.lower(), who, text, is_rep=rep)


class Addressed:
    async def classify(self, *_args: Any) -> Any:
        from demo_agent.meeting.addressed import ClassifierResult

        return ClassifierResult(True, 0.9)


def build(
    script: list[Scripted],
    *,
    replies: list[str] | None = None,
    persona: MeetingPersona = PERSONA,
    limits: MeetingLimits | None = None,
    services: MeetingServices | None = None,
    delay_s: float = 0.0,
) -> tuple[MeetingMode, FakeMeetingTransport, list[tuple[str, dict[str, Any]]], VirtualClock]:
    clock = VirtualClock()
    transport = FakeMeetingTransport(script, clock=clock)
    events: list[tuple[str, dict[str, Any]]] = []
    mode = MeetingMode(
        transport,
        persona,
        AddressedDecider("Eva", ("Ava",), Addressed(), clock=clock),
        responder_from_lines(replies or [f"Answer {i}." for i in range(1, 9)], delay_s=delay_s),
        on_event=lambda t, p: events.append((t, p)),
        clock=clock,
        limits=limits,
        services=services,
    )
    return mode, transport, events, clock


# ---------------------------------------------------------------- lines, commands, disclosure


def test_tokens_keep_devanagari_words_whole() -> None:
    assert tokens("ईवा, रुकिए। आगे बढ़ो") == ["ईवा", "रुकिए", "आगे", "बढ़ो"]


@pytest.mark.parametrize(
    ("text", "kind"),
    [
        ("Eva, ruko", MeetingCommandKind.pause),
        ("Eva, ab ek minute", MeetingCommandKind.pause),
        ("Eva, रुकिए।", MeetingCommandKind.pause),
        ("Eva, आगे बढ़ो", MeetingCommandKind.resume),
        ("Eva, jaari rakho please", MeetingCommandKind.resume),
        ("Eva, recording band karo", MeetingCommandKind.stop_recording),
        ("Eva, रिकॉर्डिंग बंद करो", MeetingCommandKind.stop_recording),
        ("Eva, aap ja sakte hain, dhanyavaad", MeetingCommandKind.leave),
        ("Eva, बस इतना ही", MeetingCommandKind.leave),
        ("Eva, aage badho aur reports dikhao", None),  # a request, not resume
        ("ruko", None),  # no name
    ],
)
def test_hindi_commands(text: str, kind: MeetingCommandKind | None) -> None:
    assert match_command(text, "Eva", ("Ava",)) is kind


def test_command_languages_can_be_restricted() -> None:
    assert match_command("Eva, ruko", "Eva", languages=[lines_mod.load("en")]) is None


def test_lines_load_and_fall_back_to_english() -> None:
    assert lines_mod.available_languages() == ("en", "hi")
    assert lines_mod.load("hi-IN").language == "hi"
    assert lines_mod.load("fr").language == "en"
    assert all(cmd.phrases for lines in lines_mod.all_lines() for cmd in lines.commands)


def test_disclosure_localised_and_persona_override() -> None:
    hi = disclosure_text("Eva", "Acme", "Books", True, "hi")
    assert "Eva" in hi and "रिकॉर्ड" in hi
    assert "रिकॉर्ड" not in spoken_disclosure("Eva", "Acme", False, "hi")
    custom = {"en": "  Custom disclosure.  ", "hi": ""}
    assert disclosure_text("Eva", "Acme", "Books", True, "en-GB", custom) == "Custom disclosure."
    assert disclosure_text("Eva", "Acme", "Books", False, "hi", custom).startswith("नमस्ते")
    assert len(disclosure_text("E", "A", "B", True, "en", {"en": "x" * 900})) == 500


async def test_hindi_meeting_uses_hindi_lines() -> None:
    persona = MeetingPersona("Eva", "Acme", "Books", language="hi")
    mode, transport, _, _ = build(
        [IN_CALL, Scripted(1, utt("Priya", "Eva, ruko", rep=True))], persona=persona
    )
    await mode.run()
    assert transport.chat[0].startswith("नमस्ते") and lines_mod.load("hi").replies.paused in transport.spoken


# ---------------------------------------------------------------- participants, events, audio


async def test_participants_reps_and_utterance_events() -> None:
    sink = MemoryParticipantSink()
    tracker = ParticipantTracker("bot")
    audio: list[AudioFrame] = []
    script = [
        IN_CALL,
        Scripted(0, ParticipantJoined(Participant("priya", "Priya", is_host=True, email="p@x.com"))),
        Scripted(1, Utterance("priya", "Priya", "Welcome all", duration_ms=900, language="en")),
        Scripted(1, AudioFrame(None, b"mixed")),
        Scripted(1, AudioFrame("bot", b"own")),
        Scripted(1, ParticipantLeft("priya")),
    ]
    sync = ParticipantSync(tracker, sink, interval_s=0)
    services = MeetingServices(tracker=tracker, sync=sync, audio_sink=audio.append)
    mode, _, events, _ = build(script, services=services)
    await mode.run()
    final = [p for t, p in events if t == "utterance.final"]
    assert final == [
        {
            "text": "Welcome all",
            "language": "en",
            "speaker_name": "Priya",
            "confidence": None,
            "participant_id": "priya",
            "duration_ms": 900,
        }
    ]
    assert mode.state.host_has_spoken  # host flag from the participant event makes her a rep
    assert [f.pcm for f in audio] == [b"mixed"]
    assert sink.latest[0].talk_time_s == 1 and tracker.humans_present == 0


# ---------------------------------------------------------------- screenshare, caps, alone, removal


async def test_screenshare_pauses_narration_and_queues_questions() -> None:
    script = [
        IN_CALL,
        Scripted(0, ParticipantJoined(Participant("tom", "Tom"))),
        Scripted(0, utt("Tom", "Eva, how do refunds work?")),
        Scripted(0.1, ScreenshareChanged("tom", True)),
        Scripted(0, ScreenshareChanged("aisha", True)),  # a second share: still waiting
        Scripted(0.1, utt("Aisha", "Eva, what about invoices?")),
        Scripted(0.1, ScreenshareChanged("tom", False)),  # not the current sharer
        Scripted(0.1, ParticipantLeft("aisha")),  # the sharer leaving ends the share
        Scripted(2.0, utt("Tom", "thanks")),
    ]
    transport = FakeMeetingTransport(script)
    mode = MeetingMode(
        transport,
        PERSONA,
        AddressedDecider("Eva", ("Ava",), Addressed()),
        responder_from_lines(["Refunds answer.", "Invoices answer."], delay_s=0.3),
    )
    await asyncio.wait_for(mode.run(), timeout=10)
    assert transport.spoken == [
        EN.screenshare_wait,
        EN.next_question.format(name="Tom"),
        "Refunds answer.",
        EN.next_question.format(name="Aisha"),
        "Invoices answer.",
    ]


async def test_meeting_cap_says_the_time_limit_line_and_leaves() -> None:
    mode, transport, _, _ = build(
        [IN_CALL, Scripted(61 * 60, utt("Tom", "still here"))],
        limits=MeetingLimits(max_minutes=60, tick_s=None),
    )
    assert await mode.run() == EndReason.max_duration
    assert transport.spoken[-1] == EN.time_limit and transport.left


async def test_leaves_30s_after_the_last_human_left() -> None:
    script = [
        IN_CALL,
        Scripted(0, ParticipantJoined(Participant("tom", "Tom"))),
        Scripted(1, ParticipantLeft("tom")),
        Scripted(10, ParticipantJoined(Participant("tom", "Tom"))),  # back within the grace
        Scripted(1, ParticipantLeft("tom")),
        Scripted(20, ChatPost("x", "X", "noise")),
        Scripted(15, ChatPost("x", "X", "noise")),
        Scripted(5, utt("Tom", "never delivered")),
    ]
    mode, transport, _, _ = build(script)
    assert await mode.run() == EndReason.meeting_ended
    assert transport.left and transport.spoken[-1] != CLOSING_LINE  # nobody to say goodbye to


async def test_real_time_watchdog_applies_timers() -> None:
    transport = FakeMeetingTransport([IN_CALL, Scripted(0.5, utt("Tom", "hm"))])
    mode = MeetingMode(
        transport,
        PERSONA,
        AddressedDecider("Eva"),
        responder_from_lines([]),
        limits=MeetingLimits(max_minutes=0.001, tick_s=0.02),
    )
    assert await asyncio.wait_for(mode.run(), timeout=5) == EndReason.max_duration


@pytest.mark.parametrize(
    ("script_tail", "reason"),
    [
        ([Scripted(0, ParticipantJoined(Participant("t", "T"))),
          Scripted(1, BotStateChange(MeetingBotState.left))],
         EndReason.removed_from_meeting),
        ([Scripted(1, BotStateChange(MeetingBotState.left))], EndReason.meeting_ended),
        ([Scripted(1, BotStateChange(MeetingBotState.failed))], EndReason.worker_error),
    ],
)  # fmt: skip
async def test_end_reasons_from_bot_state(script_tail: list[Scripted], reason: EndReason) -> None:
    mode, _, _, _ = build([IN_CALL, *script_tail])
    assert await mode.run() == reason


async def test_commands_end_reasons_and_control_plane_message() -> None:
    from datetime import UTC, datetime
    from uuid import uuid4

    mode, transport, _, _ = build([IN_CALL])
    await mode.run()
    message = MeetingCommand(
        message_id=uuid4(),
        sent_at=datetime.now(UTC),
        schema_version=1,
        command=MeetingCommandKind.leave,
        by=MeetingCommandSource.api,
    )
    await mode.handle_command_message(message)
    assert mode.state.end_reason == EndReason.admin_ended and transport.left
    await mode.apply_command(MeetingCommandKind.leave, MeetingCommandSource.voice)  # already left: no-op
    assert transport.spoken.count(CLOSING_LINE) == 1


# ---------------------------------------------------------------- tools


class NoBrowser:
    async def execute(self, tool: str, args: dict[str, Any]) -> c.ToolResult:
        raise AssertionError("not a browser tool")


async def _call(dispatcher: ToolDispatcher, name: str, **args: Any) -> c.ToolResult:
    return await dispatcher.execute(ToolCall(id="1", name=name, arguments=args))


async def test_meeting_tools_through_the_dispatcher() -> None:
    stage = MemoryStagePublisher()
    mode, transport, events, _ = build([IN_CALL], services=MeetingServices(stage=stage))
    await mode.run()
    ctx = ToolContext(browser=NoBrowser(), emit=lambda t, p: events.append((t, p)), meeting=mode)  # type: ignore[arg-type]
    d = ToolDispatcher(ctx, "meeting")
    assert (await _call(d, "send_meeting_chat", text="**Docs**: [guide](https://docs.example/x)")).ok
    assert transport.chat[-1] == "Docs: guide (https://docs.example/x)"
    assert not (await _call(d, "send_meeting_chat", text="**")).ok
    assert (await _call(d, "set_presence", state="paused")).ok and mode.state.presence is Presence.paused
    assert (await _call(d, "set_presence", state="active")).ok
    assert (await _call(d, "switch_output", mode="camera")).ok and transport.outputs == ["camera"]
    # present_slides is task 2.4's handler (hook in tools/dispatcher.py): not served by this build
    slides = await _call(d, "present_slides", deck_id="d1", slide_index=0)
    assert slides.error_code is c.ErrorCode.NOT_AVAILABLE_IN_CHANNEL
    assert stage.messages == [
        PersonaMessage(name="Eva"),
        PresenceMessage(state="paused"),
        PresenceMessage(state="active"),
    ]
    left = await _call(d, "leave_meeting", reason="done", goodbye_line="  Bye all!  ")
    assert left.ok and transport.spoken[-1] == "Bye all!" and mode.state.end_reason is EndReason.buyer_done
    widget = ToolDispatcher(ctx, "widget")
    assert (
        await _call(widget, "leave_meeting", reason="x")
    ).error_code is c.ErrorCode.NOT_AVAILABLE_IN_CHANNEL
    no_meeting = ToolDispatcher(ToolContext(browser=NoBrowser(), emit=lambda t, p: None), "meeting")  # type: ignore[arg-type]
    for name, args in (
        ("send_meeting_chat", {"text": "x"}),
        ("set_presence", {"state": "active"}),
        ("switch_output", {"mode": "camera"}),
        ("leave_meeting", {"reason": "x"}),
    ):
        assert (await _call(no_meeting, name, **args)).error_code is c.ErrorCode.NOT_AVAILABLE_IN_CHANNEL


async def test_stage_failures_are_harmless() -> None:
    class BrokenStage:
        async def publish(self, message: Any) -> None:
            raise RuntimeError("room gone")

    mode, _, _, _ = build([IN_CALL], services=MeetingServices(stage=BrokenStage()))
    await mode.run()
    assert (await mode.set_presence("paused")).ok and mode.state.presence is Presence.paused


async def test_chat_guard_applies_claim_rules() -> None:
    sf = SpeechFilter("I'll confirm that with the team.", channel="meeting")
    sf.new_turn([])
    vetted = vet_chat(
        "Docs: https://d.example. It costs $49 per month. Ask me anything.", sf, "I'll confirm."
    )
    assert vetted.text == "Docs: https://d.example. I'll confirm. Ask me anything."
    assert vetted.open_questions == ("It costs $49 per month.",)
    assert vet_chat("**hi**", None, "x").text == "hi"
    assert strip_markdown("# Title\n- item one\n\n") == "Title\nitem one"
    mode, transport, events, _ = build(
        [IN_CALL], services=MeetingServices(chat_guard=chat_guard(lambda: sf, "W."))
    )
    await mode.run()
    assert (await mode.post_chat("We are SOC 2 certified.")).ok
    assert transport.chat[-1] == "W." and ("open_question", {"text": "We are SOC 2 certified."}) in events


async def test_agent_responder_and_speak_gate() -> None:
    turns: list[str] = []
    mode: MeetingMode | None = None

    async def handle_turn(text: str) -> None:
        turns.append(text)
        assert mode is not None
        await mode.speak("Spoken by the loop.")

    transport = FakeMeetingTransport([IN_CALL, Scripted(0, utt("Tom", "Eva, show reports?"))])
    mode = MeetingMode(transport, PERSONA, AddressedDecider("Eva"), agent_responder(handle_turn))
    await asyncio.wait_for(mode.run(), timeout=5)
    assert turns == ["Tom: Eva, show reports?"] and transport.spoken == ["Spoken by the loop."]
    await mode.apply_command(MeetingCommandKind.pause, MeetingCommandSource.api)
    await mode.speak("dropped while paused")
    assert "dropped while paused" not in transport.spoken


def test_question_queue() -> None:
    q = QuestionQueue(max_queued=2)
    assert q.push(Question("a", "A", "1")) and q.push(Question("b", "B", "2"))
    assert q.push(Question("a", "A", "1b"))  # replaces A's older question
    assert not q.push(Question("c", "C", "3"))
    assert q.push(Question("b", "B", "front"), front=True)
    assert len(q) == 2 and q.pop() == Question("b", "B", "front")
    q.clear()
    assert q.pop() is None


# ---------------------------------------------------------------- readability and stage


class FakePage:
    def __init__(self) -> None:
        self.scripts: list[str] = []
        self.evaluated: list[str] = []

    async def add_init_script(self, script: str) -> None:
        self.scripts.append(script)

    async def evaluate(self, expression: str) -> object:
        self.evaluated.append(expression)
        return None


async def test_readability_settings_and_zoom() -> None:
    meeting = for_channel("meeting", 110)
    assert (
        meeting.zoom_percent,
        meeting.cursor_scale,
        meeting.highlight_font_px,
        meeting.after_change_ms,
    ) == (
        125,
        1.3,
        20,
        400,
    )
    assert for_channel("meeting", 150).zoom_percent == 150
    widget = for_channel("widget", 10)
    assert widget.zoom_percent == 50 and widget.cursor_scale == 1.0 and widget.after_change_ms == 0
    assert "'1.25'" in zoom_script(125) and "'3.0'" in zoom_script(999)
    page = FakePage()
    await apply_zoom(page, 100)
    assert page.scripts == []
    await apply_zoom(page, 125)
    assert page.scripts == page.evaluated == [zoom_script(125)]


async def test_data_channel_stage_publisher() -> None:
    sent: list[tuple[bytes, str]] = []

    async def send(data: bytes, topic: str) -> None:
        sent.append((data, topic))

    await DataChannelStagePublisher(send).publish(PresenceMessage(state="paused"))
    assert sent == [(b'{"type":"presence","state":"paused"}', "stage")]
