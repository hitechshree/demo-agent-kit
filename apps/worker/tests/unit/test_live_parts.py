"""Task 1.7 building blocks: turn timing, event sink, lines, language id, persona parsing, voice helpers."""

from __future__ import annotations

from typing import Any

import pytest

from demo_agent.agent.lines import EN, HI, language_name, lines_for, localize
from demo_agent.contracts.models import EventActor
from demo_agent.i18n.voices import PersonaVoice
from demo_agent.session.agent_events import SessionEventSink, turn_ref
from demo_agent.session.context import SessionContext
from demo_agent.session.conversation import _chat_text, supported_languages
from demo_agent.session.live_agent import session_language
from demo_agent.telemetry.turn_timing import TurnTimeline
from demo_agent.voice.language import detect_text_language
from demo_agent.voice.livekit_voice import eos_ns
from tests.unit.conftest import context_dict
from tests.unit.live_fakes import FakeRecorder, spans_pair

MS = 1_000_000


def test_voice_turn_latency_payload_breaks_down_the_wait() -> None:
    t = TurnTimeline("t_0001", voice=True, started_ns=500 * MS, eos_ns=0, stt_final_ns=200 * MS)
    t.mark_llm(600 * MS, 900 * MS)
    t.mark_llm(1000 * MS, 1100 * MS)  # only the first call counts
    t.mark_audio(1000 * MS, filler=True)
    t.mark_audio(1300 * MS, filler=False)
    t.mark_audio(1400 * MS, filler=False)
    assert t.latency_payload() == {
        "eos_to_stt_ms": 200,
        "stt_to_llm_first_token_ms": 700,
        "llm_to_tts_first_audio_ms": 400,
        "total_ms": 1000,
        "filler": True,
    }


def test_no_latency_for_typed_or_silent_turns() -> None:
    assert TurnTimeline("t", voice=False, started_ns=0).latency_payload() is None
    silent = TurnTimeline("t", voice=True, started_ns=0, eos_ns=0)
    assert silent.latency_payload() is None
    silent.mark_audio(5 * MS, filler=False)
    payload = silent.latency_payload()
    assert payload is not None and payload["stt_to_llm_first_token_ms"] is None


def test_turn_spans_have_stage_children_with_measured_times() -> None:
    spans, exporter = spans_pair()
    t = TurnTimeline("t_0002", voice=True, started_ns=400 * MS, eos_ns=0, stt_final_ns=100 * MS)
    root = spans.begin(t, "widget")
    with spans.current(root), spans.stage("observe"):
        pass
    t.mark_llm(450 * MS, 700 * MS)
    t.mark_audio(900 * MS, filler=False)
    t.ended_ns = 2000 * MS
    spans.finish(t, root, interrupted=True)
    got = {s.name: s for s in exporter.get_finished_spans()}
    assert set(got) == {"turn", "observe", "vad.eos", "stt.final", "llm.first_token", "tts.first_audio"}
    turn = got["turn"]
    assert turn.attributes is not None and turn.attributes["interrupted"] is True
    assert all(s.parent is not None and s.parent.span_id == turn.context.span_id
               for n, s in got.items() if n != "turn")  # fmt: skip
    stt = got["stt.final"]
    assert stt.end_time is not None and stt.start_time is not None
    assert stt.end_time - stt.start_time == 100 * MS


def test_event_sink_maps_actor_turn_latency_and_drops_unknown_types() -> None:
    recorder = FakeRecorder()
    ui: list[tuple[str, dict[str, Any]]] = []
    sink = SessionEventSink(recorder, ui=lambda topic, msg: ui.append((topic, msg)))
    sink.turn_id = turn_ref(7)
    sink("tool.call", {"tool": "click"})
    sink("tool.result", {"tool": "click", "ok": True, "latency_ms": 42})
    sink("not.a.type", {})
    sink("lead.captured", {"name": "A"})
    sink("booking.offered", {"link": ""})
    sink("booking.made", {"slot": "x"})
    assert [(e.type, e.actor, e.turn_id) for e in recorder.events][:2] == [
        ("tool.call", EventActor.agent, "t_0007"), ("tool.result", EventActor.system, "t_0007"),
    ]  # fmt: skip
    result = recorder.of("tool.result")[0]
    assert result.latency_ms == 42 and "latency_ms" not in result.payload
    assert len(recorder.events) == 5
    assert ui == [("ui", {"type": "lead_captured"}), ("ui", {"type": "booking_made"})]


def test_event_sink_survives_a_failing_recorder() -> None:
    def broken(*args: Any, **kwargs: Any) -> object:
        raise RuntimeError("x")

    SessionEventSink(broken)("tool.call", {})  # no exception


def test_lines_follow_the_language_and_localize_known_lines() -> None:
    assert lines_for("hi") is HI and lines_for("fr") is EN
    assert language_name("hi") == "Hindi" and language_name("xx") == "xx"
    assert localize(EN.closing, "hi") == HI.closing
    assert localize("custom text", "hi") == "custom text"


@pytest.mark.parametrize(
    ("text", "lang"),
    [("show me reports", "en"), ("मुझे रिपोर्ट दिखाइए", "hi"), ("1234 !!", None), ("SOC2 रिपोर्ट", "hi")],
)
def test_detect_text_language_by_script(text: str, lang: str | None) -> None:
    assert detect_text_language(text) == lang


def test_supported_languages_and_session_language() -> None:
    assert supported_languages(["hi-IN", "en", "fr", "hi"], ["en", "hi"]) == ("hi", "en")
    assert supported_languages(["fr"], ["en", "hi"]) == ("en",)
    ctx = SessionContext.model_validate(context_dict())
    assert session_language(ctx, ("hi", "en")) == "en"
    assert session_language(ctx, ("hi",)) == "hi"


def test_persona_qualification_fields_and_voice_are_parsed_tolerantly() -> None:
    data = context_dict()
    data["persona"]["qualification_fields"] = [
        {"key": "team_size", "question": "How big is your team?", "required": True},
        {"key": "broken"},
        "nonsense",
    ]
    data["persona"]["voice"] = {"provider": "piper", "voice_id": "lessac", "speed": 1.0}
    persona = SessionContext.model_validate(data).persona
    assert [f.key for f in persona.qualification_fields] == ["team_size"]
    assert persona.voice == PersonaVoice(provider="piper", voice_id="lessac", speed=1.0)
    data["persona"]["qualification_fields"] = {"not": "a list"}
    data["persona"]["voice"] = "x"
    persona = SessionContext.model_validate(data).persona
    assert persona.qualification_fields == () and persona.voice == PersonaVoice()
    data["persona"]["voice"] = {"provider": "piper", "speed": 99}
    assert SessionContext.model_validate(data).persona.voice == PersonaVoice()


def test_chat_text_accepts_plain_and_json_and_caps_length() -> None:
    assert _chat_text(b"hello") == "hello"
    assert _chat_text(b'{"text": "hi"}') == "hi"
    assert _chat_text(b'{"other": 1}') == ""
    assert len(_chat_text(b"x" * 10_000)) == 2000


def test_eos_conversion_from_wall_clock() -> None:
    assert eos_ns(None, now_ns=5_000) == 5_000
    assert eos_ns(99.5, now_wall=100.0, now_ns=10_000_000_000) == 9_500_000_000
    assert eos_ns(10.0, now_wall=100.0, now_ns=10_000_000_000) == 8_000_000_000  # lag capped at 2 s


async def test_live_factory_maps_worker_settings() -> None:
    import httpx

    from demo_agent.config import WorkerSettings
    from demo_agent.contracts.models import SessionChannel
    from demo_agent.providers.embeddings import OllamaEmbeddings, OpenAICompatEmbeddings
    from demo_agent.session import live_factory as lf

    s = WorkerSettings(
        _env_file=None,
        voice_languages="hi, en",
        voice_models_dir="models",
        llm_fallback_models="ollama/a,ollama/b",
        max_tool_steps=5,
    )
    brain = lf.brain_settings(s)
    assert brain.max_steps == 5 and brain.fallback_models == s.fallback_models
    cfg = lf.voice_config(s, "meeting")
    assert cfg.languages == ("hi", "en") and cfg.default_language == "hi" and cfg.channel == "meeting"
    assert not cfg.preemptive and cfg.models_root is not None
    assert lf._channel(SessionChannel.meeting) == "meeting" and lf._channel(SessionChannel.widget) == "widget"
    async with httpx.AsyncClient() as http:
        assert isinstance(lf.embedder(s, http), OllamaEmbeddings)
        assert lf.embedder(WorkerSettings(_env_file=None, embedding_model="openai/x"), http) is None
        keyed = WorkerSettings(_env_file=None, embedding_model="openai/x", openai_api_key="k")
        assert isinstance(lf.embedder(keyed, http), OpenAICompatEmbeddings)
    assert WorkerSettings(_env_file=None, voice_languages=" , ").voice_language_list == ("en",)
