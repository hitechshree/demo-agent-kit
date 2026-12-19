"""Task 1.7: the production live session wired end to end with fakes (LLM, browser, room data, voice)."""

from __future__ import annotations

import asyncio
import json
import time
from collections.abc import AsyncIterator, Sequence
from typing import Any

import pytest

from demo_agent import contracts as c
from demo_agent.agent.lines import EN, HI
from demo_agent.agent.loop import INTERRUPTED_MARK
from demo_agent.contracts.models import EndReason, EventActor
from demo_agent.providers.llm import (
    ChatMessage,
    FakeLlmProvider,
    LlmResponse,
    StreamEvent,
    TextDelta,
    ToolCall,
    ToolSpec,
)
from demo_agent.session.brain import ReloginBrowser
from demo_agent.session.recovery import reconnect
from tests.unit.live_fakes import FakeVoice, live_rig, metric_points

HINDI_LONG = "मुझे आपकी रिपोर्ट वाली स्क्रीन अभी दिखाइए कृपया"


def say(text: str) -> LlmResponse:
    return LlmResponse(text=text, tool_calls=(), model="m", input_tokens=10, output_tokens=3)


def call(name: str, text: str = "", **args: Any) -> LlmResponse:
    return LlmResponse(text=text, tool_calls=(ToolCall(id="1", name=name, arguments=args),), model="m")


class SlowLlm(FakeLlmProvider):
    """Waits before the first event of every streamed call (a cold local model)."""

    def __init__(self, script: list[LlmResponse], delay_s: float) -> None:
        super().__init__(script=script)
        self.delay_s = delay_s

    async def stream(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> AsyncIterator[StreamEvent]:
        await asyncio.sleep(self.delay_s)
        async for event in super().stream(model, messages, tools):
            yield event


def system_prompts(llm: FakeLlmProvider) -> list[str]:
    return [msgs[0].content for _, msgs, _ in llm.requests if msgs and msgs[0].role == "system"]


# ------------------------------------------------------------------ chat path


async def test_chat_message_runs_the_same_loop_and_replies_as_chat_captions_and_speech() -> None:
    llm = FakeLlmProvider(script=[say("The reports page shows revenue. Want to see it?")])
    voice = FakeVoice()
    rig = await live_rig(llm, voice=voice)
    await rig.agent.on_data("chat", b"What does the reports page show?")
    await rig.idle()
    captions = rig.data.topic("captions")
    assert [m["text"] for m in captions] == ["The reports page shows revenue.", "Want to see it?"]
    assert all(m["speaker"] == "agent" and m["final"] for m in captions)
    assert rig.data.topic("chat") == [{"text": "The reports page shows revenue. Want to see it?"}]
    assert voice.texts() == ["The reports page shows revenue.", "Want to see it?"]  # spoken unless muted
    finals = rig.recorder.of("utterance.final")
    assert [(e.actor, e.payload["text"]) for e in finals] == [
        (EventActor.visitor, "What does the reports page show?"),
        (EventActor.agent, "The reports page shows revenue. Want to see it?"),
    ]
    assert {e.turn_id for e in finals} == {"t_0001"}
    assert rig.recorder.of("turn.latency") == []  # typed turns stay out of voice_turn_latency_ms
    assert rig.usage.llm_tokens == {"fast/m": [10, 3]}
    assert rig.usage.tts_by_provider == {"fake-tts": len("The reports page shows revenue.Want to see it?")}
    await rig.agent.aclose()


async def test_muted_speaker_keeps_chat_replies_text_only_and_json_chat_is_accepted() -> None:
    llm = FakeLlmProvider(script=[say("Sure.")])
    voice = FakeVoice()
    rig = await live_rig(llm, voice=voice)
    await rig.agent.on_data("telemetry", json.dumps({"type": "speaker", "muted": True}).encode())
    await rig.agent.on_data("chat", json.dumps({"text": "hello there"}).encode())
    await rig.idle()
    assert voice.texts() == [] and rig.data.topic("chat") == [{"text": "Sure."}]
    await rig.agent.on_data("telemetry", b"not json")  # ignored
    await rig.agent.on_data("chat", b"   ")  # blank: no turn
    await rig.idle()
    assert len(rig.recorder.of("utterance.final")) == 2
    await rig.agent.aclose()


async def test_without_voice_the_session_is_text_only() -> None:
    llm = FakeLlmProvider(script=[say("Hi!")])
    rig = await live_rig(llm, voice=None)
    await rig.agent.on_data("chat", b"hi")
    await rig.idle()
    assert rig.data.topic("chat") == [{"text": "Hi!"}]
    await rig.agent.say(EN.idle_prompt)
    assert rig.data.topic("captions")[-1]["text"] == EN.idle_prompt
    assert rig.data.topic("chat")[-1] == {"text": EN.idle_prompt}  # the buyer was typing
    await rig.agent.aclose()


# ----------------------------------------------------------------- voice path


async def voice_turn(rig: Any, text: str, language: str = "en", eos_ago_ms: int = 300) -> None:
    conv = rig.conversation
    conv.on_user_speaking()
    conv.on_user_silent(time.monotonic_ns() - eos_ago_ms * 1_000_000)
    conv.on_transcript(text, language, True)
    conv.on_user_turn(text)
    await rig.idle()


async def test_voice_turn_emits_turn_latency_metrics_spans_and_usage() -> None:
    llm = FakeLlmProvider(script=[call("click", "Opening the reports.", element_id=1), say("Here they are.")])
    voice = FakeVoice()
    rig = await live_rig(llm, voice=voice)
    await voice_turn(rig, "show me the reports")
    assert voice.texts() == ["Opening the reports.", "Here they are."]
    assert rig.browser.executed == [("click", {"element_id": 1})]
    (latency,) = rig.recorder.of("turn.latency")
    p = latency.payload
    assert set(p) == {
        "eos_to_stt_ms", "stt_to_llm_first_token_ms", "llm_to_tts_first_audio_ms", "total_ms", "filler",
    }  # fmt: skip
    assert p["total_ms"] >= 300 and latency.latency_ms == p["total_ms"] and p["filler"] is False
    assert p["eos_to_stt_ms"] >= 300 and p["stt_to_llm_first_token_ms"] is not None
    assert latency.turn_id == "t_0001"
    (result,) = rig.recorder.of("tool.result")
    assert result.latency_ms is not None and "latency_ms" not in result.payload
    assert [e.type for e in rig.recorder.events if e.type.startswith("tool.")] == ["tool.call", "tool.result"]
    points = metric_points(rig.reader)
    assert {pt.attributes["model"] for pt in points["llm_first_token_ms"]} == {"fast/m"}
    assert points["observation_build_ms"][0].count >= 2
    spans = {s.name for s in rig.exporter.get_finished_spans()}
    assert {"turn", "stt.final", "llm.first_token", "tts.first_audio", "tool.click", "observe"} <= spans
    assert {"vad.eos"} <= spans
    assert rig.usage.stt_by_provider["fake-tts"] >= 0
    await rig.agent.aclose()


async def test_visitor_transcripts_are_captioned_interim_and_final() -> None:
    rig = await live_rig(FakeLlmProvider(script=[]), voice=FakeVoice())
    rig.conversation.on_transcript("show me", "en", False)
    rig.conversation.on_transcript("show me the", "en", True)
    await rig.idle()
    captions = rig.data.topic("captions")
    assert [(m["speaker"], m["final"], m["id"]) for m in captions] == [
        ("visitor", False, "u0"), ("visitor", True, "u0"),
    ]  # fmt: skip
    await rig.agent.aclose()


async def test_filler_plays_once_when_the_llm_is_slow() -> None:
    llm = SlowLlm([say("Here you go.")], delay_s=0.4)
    voice = FakeVoice()
    rig = await live_rig(llm, voice=voice, filler_after_s=0.1)
    for _ in range(10):  # fillers are pre-generated in the background at session start
        await asyncio.sleep(0)
    assert rig.conversation._fillers is not None and set(rig.conversation._fillers.audio) == {"en", "hi"}
    await voice_turn(rig, "show me customers", eos_ago_ms=0)
    assert len(voice.texts(clips=True)) == 1 and voice.texts(clips=True)[0] in (
        "Sure,",
        "Okay,",
        "Let me check,",
    )
    assert voice.texts() == ["Here you go."]
    (latency,) = rig.recorder.of("turn.latency")
    assert latency.payload["filler"] is True
    assert latency.payload["total_ms"] < latency.payload["stt_to_llm_first_token_ms"] + 400
    await rig.agent.aclose()


# --------------------------------------------------------------------- barge-in


async def test_barge_in_stops_speech_cancels_the_turn_and_keeps_heard_text_in_history() -> None:
    llm = FakeLlmProvider(script=[say("First sentence. Second sentence. Third sentence."), say("Okay.")])
    voice = FakeVoice(auto_play=False)
    rig = await live_rig(llm, voice=voice)
    conv = rig.conversation
    await conv.submit("tell me everything", "en", voice=True)
    for _ in range(20):
        await asyncio.sleep(0)
    assert len(voice.said) == 3 and not any(p.done() for p in voice.said)
    voice.said[0].finish()  # the buyer heard the first sentence, then talked over the second
    voice.barge_in()
    await rig.idle()
    assert voice.stops >= 1 and all(p.done() for p in voice.said)
    (cut,) = rig.recorder.of("utterance.interrupted")
    assert cut.payload == {"spoken_chars": len("First sentence."), "total_chars": len(
        "First sentence. Second sentence. Third sentence.")}  # fmt: skip
    agent_final = [e for e in rig.recorder.of("utterance.final") if e.actor is EventActor.agent]
    assert agent_final[-1].payload["text"] == "First sentence."
    history = rig.agent.brain.loop._svc.history
    assert history is not None
    assert history.messages()[-1].content.endswith(INTERRUPTED_MARK)
    assert "First sentence." in history.messages()[-1].content
    assert "Second" not in history.messages()[-1].content
    # the next turn runs normally
    voice.auto_play = True
    await conv.submit("ok go on", "en", voice=True)
    await rig.idle()
    assert voice.texts()[-1] == "Okay."
    await rig.agent.aclose()


async def test_a_new_turn_interrupts_the_running_turn_but_the_browser_action_finishes() -> None:
    gate = asyncio.Event()
    finished: list[str] = []
    llm = FakeLlmProvider(script=[call("click", "Opening it.", element_id=1), say("Something else.")])
    voice = FakeVoice()
    rig = await live_rig(llm, voice=voice)

    def slow_click(tool: str, args: dict[str, Any], browser: Any) -> c.ToolResult:
        finished.append(tool)
        return c.ToolResult(ok=True, message="done", page_changed=False, duration_ms=1)

    async def execute(tool: str, raw_args: dict[str, Any]) -> c.ToolResult:
        await gate.wait()
        return slow_click(tool, raw_args, rig.browser)

    rig.browser.execute = execute  # type: ignore[method-assign]
    conv = rig.conversation
    await conv.submit("open reports", "en", voice=False)
    for _ in range(20):
        await asyncio.sleep(0)
    submit = asyncio.create_task(conv.submit("actually, something else", "en", voice=False))
    for _ in range(5):
        await asyncio.sleep(0)
    assert not submit.done()  # waits for the running browser action (shielded) before the next turn
    gate.set()
    await submit
    await rig.idle()
    assert finished == ["click"]
    assert rig.data.topic("chat")[-1] == {"text": "Something else."}
    await rig.agent.aclose()


# --------------------------------------------------------------------- language


async def test_language_switches_after_one_long_utterance_and_everything_follows() -> None:
    llm = FakeLlmProvider(script=[say("नमस्ते।")])
    voice = FakeVoice()
    rig = await live_rig(llm, voice=voice)
    await rig.agent.on_data("chat", HINDI_LONG.encode())
    await rig.idle()
    (switched,) = rig.recorder.of("language.switched")
    assert switched.payload == {"from": "en", "to": "hi"}
    assert voice.languages == ["en", "hi"]  # set at attach, then switched
    assert system_prompts(llm)[-1].count("Hindi") >= 1
    assert rig.conversation.lines() is HI
    assert rig.agent.brain.speech_filter._will_confirm == HI.will_confirm
    assert rig.agent.brain.speech_filter._extra_claim_check is not None  # localised claim words (ADR 0039)
    await rig.agent.say(EN.closing, closing=True)
    assert rig.data.topic("captions")[-1]["text"] == HI.closing  # fixed lines follow the language
    await rig.agent.say(EN.closing, closing=True)  # said once only
    assert [m["text"] for m in rig.data.topic("captions")].count(HI.closing) == 1
    await rig.agent.aclose()


async def test_short_utterances_need_two_in_a_row_and_picker_switches_at_once() -> None:
    llm = FakeLlmProvider(script=[say("a"), say("b"), say("c")])
    rig = await live_rig(llm, voice=FakeVoice())
    await voice_turn(rig, "नमस्ते", language="hi")
    assert rig.recorder.of("language.switched") == []
    await voice_turn(rig, "रिपोर्ट", language="hi")
    assert [e.payload["to"] for e in rig.recorder.of("language.switched")] == ["hi"]
    await rig.agent.on_data("telemetry", json.dumps({"type": "language", "language": "en-US"}).encode())
    await rig.agent.on_data("telemetry", json.dumps({"type": "language", "language": "fr"}).encode())
    assert [e.payload["to"] for e in rig.recorder.of("language.switched")] == ["hi", "en"]
    await rig.agent.aclose()


async def test_unsupported_persona_language_is_ignored_and_session_language_is_used() -> None:
    rig = await live_rig(
        FakeLlmProvider(script=[]),
        voice=FakeVoice(),
        persona={"languages": ["hi", "fr"]},
        languages=("en", "hi"),
    )
    assert rig.conversation.language == "hi" and rig.conversation._cfg.languages == ("hi",)
    await rig.agent.aclose()


# ------------------------------------------------------------- ending and tools


async def test_end_session_tool_speaks_closing_line_once_and_requests_the_end() -> None:
    llm = FakeLlmProvider(
        script=[call("end_session", "Thanks!", reason="buyer_done", closing_line="Bye for now."), say("")]
    )
    voice = FakeVoice()
    rig = await live_rig(llm, voice=voice)
    await rig.agent.on_data("chat", b"that's all, thanks")
    await rig.idle()
    assert rig.ended == [EndReason.buyer_done]
    assert "Bye for now." in voice.texts()
    await rig.agent.say(EN.closing, closing=True)  # the lifecycle's closing line is not repeated
    assert "Thanks for your time today. Goodbye!" not in voice.texts()
    await rig.agent.aclose()


async def test_booking_link_is_shown_in_ui_and_chat() -> None:
    llm = FakeLlmProvider(script=[call("book_meeting", "Here is a link."), say("Done.")])
    rig = await live_rig(llm, voice=FakeVoice())
    await rig.agent.on_data("chat", b"can we book a call")
    await rig.idle()
    assert {"type": "show_booking", "url": "https://cal.test/eva"} in rig.data.topic("ui")
    assert {"text": "https://cal.test/eva"} in rig.data.topic("chat")
    (offered,) = rig.recorder.of("booking.offered")
    assert offered.actor is EventActor.agent
    await rig.agent.aclose()


async def test_tts_failure_sends_captions_and_notifies_once() -> None:
    llm = FakeLlmProvider(script=[say("One. Two.")])
    voice = FakeVoice(fail_say=True)
    rig = await live_rig(llm, voice=voice)
    rig.conversation._tts._after_s = -1.0  # captions-only at once
    await rig.agent.on_data("chat", b"hello")
    await rig.idle()
    texts = [m["text"] for m in rig.data.topic("captions")]
    assert texts[:2] == ["One.", "Two."] or "One." in texts
    assert texts.count(EN.captions_only) == 1
    await rig.agent.aclose()


async def test_first_token_timeout_falls_back_to_the_next_model() -> None:
    class Stalls(FakeLlmProvider):
        async def stream(
            self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
        ) -> AsyncIterator[StreamEvent]:
            if model == "fast/m":
                await asyncio.sleep(10)
            yield TextDelta("Backup answer.")
            yield say("Backup answer.")

    llm = Stalls(script=[])
    rig = await live_rig(llm, voice=FakeVoice(), fallbacks=("backup/m",))
    rig.agent.brain.loop._llm._timeout_s = 0.05  # type: ignore[attr-defined]
    await rig.agent.on_data("chat", b"hello")
    await rig.idle()
    assert rig.data.topic("chat") == [{"text": "Backup answer."}]
    await rig.agent.aclose()


async def test_unexpected_turn_error_does_not_end_the_session() -> None:
    rig = await live_rig(FakeLlmProvider(script=[]), voice=FakeVoice())

    async def broken(utterance: str) -> object:
        raise RuntimeError("bug")

    rig.agent.brain.handle_turn = broken  # type: ignore[method-assign]
    await rig.agent.on_data("chat", b"hello")
    await rig.idle()
    assert rig.ended == [] and not rig.conversation.closed
    await rig.agent.aclose()


async def test_voice_that_never_starts_leaves_a_text_session(monkeypatch: pytest.MonkeyPatch) -> None:
    class Broken(FakeVoice):
        async def start(self) -> None:
            raise ConnectionError("no audio")

    async def instant(_s: float) -> None:
        return None

    async def fast_reconnect(connect: Any, name: str) -> Any:
        return await reconnect(connect, name, sleep=instant)

    monkeypatch.setattr("demo_agent.session.live_agent.reconnect", fast_reconnect)
    rig = await live_rig(FakeLlmProvider(script=[say("Text only.")]), voice=Broken())
    assert rig.agent.voice is None
    await rig.agent.on_data("chat", b"hi")
    await rig.idle()
    assert rig.data.topic("chat") == [{"text": "Text only."}]
    await rig.agent.aclose()


@pytest.mark.parametrize("expired_after", [True, False])
async def test_login_expired_mid_session_relogs_in_and_retries_once(expired_after: bool) -> None:
    expired = [expired_after]
    relogins: list[bool] = []

    async def login_expired() -> bool:
        return expired[0]

    async def relogin() -> None:
        relogins.append(True)
        expired[0] = False

    llm = FakeLlmProvider(
        script=[call("navigate", "Opening.", url="http://fixture:4000/reports"), say("Done.")]
    )
    rig = await live_rig(llm, voice=FakeVoice(), relogin=(login_expired, relogin))

    def changed(tool: str, args: dict[str, Any], browser: Any) -> c.ToolResult:
        return c.ToolResult(ok=True, message="ok", page_changed=True, duration_ms=1)

    rig.browser.on_execute = changed
    await rig.agent.on_data("chat", b"open reports")
    await rig.idle()
    expected = 2 if expired_after else 1
    assert [t for t, _ in rig.browser.executed] == ["navigate"] * expected
    assert len(relogins) == (1 if expired_after else 0)
    await rig.agent.aclose()


# ------------------------------------------------------------ abuse and crash


async def test_abuse_gets_one_warning_then_ends_the_session_as_abuse() -> None:
    llm = FakeLlmProvider(
        script=[
            call("end_session", reason="abuse"),
            call("end_session", reason="off_topic"),
        ]
    )
    voice = FakeVoice()
    rig = await live_rig(llm, voice=voice)
    await rig.agent.on_data("chat", b"you are useless")
    await rig.idle()
    assert rig.ended == []
    assert EN.abuse_warning in voice.texts()
    assert rig.agent.brain.control.end_reason is None
    await rig.agent.on_data("chat", b"still rude")
    await rig.idle()
    assert rig.ended == [EndReason.abuse]
    assert EN.closing in voice.texts()
    await rig.agent.aclose()


async def test_browser_crash_is_recovered_before_the_next_action_with_the_reload_line() -> None:
    crashed = [True]
    recovered: list[str] = []

    async def recover(say_line: Any) -> None:
        await say_line(EN.reloading)
        recovered.append("ok")
        crashed[0] = False

    llm = FakeLlmProvider(
        script=[call("navigate", "Opening.", url="http://fixture:4000/reports"), say("Done.")]
    )
    voice = FakeVoice()
    rig = await live_rig(llm, voice=voice, crash=(lambda: crashed[0], recover))
    await rig.agent.on_data("chat", b"open reports")
    await rig.idle()
    assert recovered == ["ok"]
    assert EN.reloading in voice.texts()
    assert [t for t, _ in rig.browser.executed] == ["navigate"]  # not replayed
    browser = rig.agent.brain.browser
    assert isinstance(browser, ReloginBrowser) and browser.recoveries == 1
    await rig.agent.aclose()


async def test_failed_browser_recovery_does_not_break_the_turn() -> None:
    async def recover(say_line: Any) -> None:
        raise RuntimeError("relaunch failed")

    def check() -> bool:
        raise RuntimeError("page gone")

    llm = FakeLlmProvider(script=[say("Still here.")])
    rig = await live_rig(llm, voice=FakeVoice(), crash=(check, recover))
    await rig.agent.on_data("chat", b"hello")
    await rig.idle()
    assert rig.data.topic("chat") == [{"text": "Still here."}]
    browser = rig.agent.brain.browser
    assert isinstance(browser, ReloginBrowser) and await browser.recover_if_crashed() is False
    await rig.agent.aclose()
