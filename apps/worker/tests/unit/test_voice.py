from __future__ import annotations

import itertools
import json
import random
from collections.abc import AsyncIterator, Callable, Sequence
from dataclasses import dataclass
from types import SimpleNamespace
from typing import Any

import httpx
import numpy as np
import pytest
import respx
from livekit import rtc
from livekit.agents import APIConnectionError, APIConnectOptions, llm

from demo_agent.providers.llm import (
    ChatMessage,
    FakeLlmProvider,
    LlmError,
    LlmResponse,
    OllamaProvider,
    OpenAICompatProvider,
    RoutingProvider,
    ThinkFilter,
)
from demo_agent.spikes.stats import percentile
from demo_agent.spikes.voice_agent import ROOM_PATTERN, metrics_payload, room_overrides
from demo_agent.spikes.voice_bench import COMBOS, TurnRow, fill_breakdown, summarize, trim_silence
from demo_agent.voice.cascaded import (
    DemoVoiceAgent,
    TurnClock,
    VoiceState,
    pcm_frames,
    turn_handling,
    wire_session,
    with_language,
    with_reply_language,
)
from demo_agent.voice.fillers import FILLER_TEXTS, FillerCache, FillerPicker
from demo_agent.voice.language import LanguageTracker, base_language
from demo_agent.voice.llm_bridge import ProviderLLM, to_provider_messages
from demo_agent.voice.loopback import SpeechTimeline, rms, split_frame
from demo_agent.voice.pipeline import VoiceConfig, VoiceConfigError, check_pipeline, stt_language
from demo_agent.voice.realtime import RealtimeUnavailableError
from demo_agent.voice.stt.base import LocalSTT, Transcript, to_pcm16_16k
from demo_agent.voice.stt.fake import FakeSttEngine
from demo_agent.voice.tts.base import LocalTTS
from demo_agent.voice.tts.fake import FakeTtsEngine
from demo_agent.voice.turn_taking import turn_taking_for

MSGS = [ChatMessage(role="user", content="hi")]


def tone(seconds: float, rate: int, amplitude: float = 0.3) -> bytes:
    t = np.arange(int(rate * seconds)) / rate
    return (amplitude * np.sin(2 * np.pi * 300 * t) * 32767).astype(np.int16).tobytes()


# ---------------------------------------------------------------- turn taking


def test_turn_taking_per_channel() -> None:
    widget, meeting = turn_taking_for("widget"), turn_taking_for("meeting")
    assert (widget.min_silence_duration_s, widget.min_interruption_words) == (0.45, 1)
    assert (meeting.min_silence_duration_s, meeting.min_interruption_words) == (0.6, 2)
    assert widget.min_endpointing_delay_s == 0.4 and widget.max_endpointing_delay_s == 2.0
    opts = turn_handling(widget, None, preemptive=True)
    assert opts["interruption"]["min_duration"] == 0.5 and "turn_detection" not in opts
    assert turn_handling(widget, "manual", preemptive=False)["turn_detection"] == "manual"


# ---------------------------------------------------------------- language


@pytest.mark.parametrize(("tag", "base"), [("hi-IN", "hi"), ("EN_us", "en"), (None, ""), ("", "")])
def test_base_language(tag: str | None, base: str) -> None:
    assert base_language(tag) == base


def test_language_switches_after_two_utterances() -> None:
    tracker = LanguageTracker(("en", "hi"), "en")
    state = tracker.initial()
    first = tracker.observe(state, "hi", "नमस्ते जी")
    assert not first.switched and first.state.current == "en"
    second = tracker.observe(first.state, "hi", "कैसे हैं")
    assert second.switched and second.state.current == "hi"


def test_language_switches_on_one_long_utterance() -> None:
    tracker = LanguageTracker(("en", "hi"), "en")
    update = tracker.observe(tracker.initial(), "hi", "क्या आप मुझे ग्राहकों की सूची दिखा सकते हैं")
    assert update.switched


def test_language_does_not_switch_on_interleaved_or_unsupported() -> None:
    tracker = LanguageTracker(("en", "hi"), "en")
    state = tracker.observe(tracker.initial(), "hi", "हां").state
    state = tracker.observe(state, "en", "ok").state  # back to English resets the candidate
    assert not tracker.observe(state, "hi", "हां").switched
    assert not tracker.observe(tracker.initial(), "fr", "bonjour tout le monde comment allez vous").switched
    assert not tracker.observe(tracker.initial(), None, "").switched


def test_language_tracker_rejects_unsupported_default() -> None:
    with pytest.raises(ValueError, match="default"):
        LanguageTracker(("en",), "hi")


# ---------------------------------------------------------------- fillers


def test_filler_picker_never_repeats_and_one_per_turn() -> None:
    picker = FillerPicker(rng=random.Random(7))
    picks = []
    for _ in range(30):
        picker.new_turn()
        picks.append(picker.pick("en", 3))
        assert picker.pick("en", 3) is None  # max one per turn
    assert all(a != b for a, b in itertools.pairwise(picks))
    assert FillerPicker().pick("en", 0) is None


async def test_filler_cache_builds_per_language() -> None:
    seen: list[tuple[str, str]] = []

    async def synth(text: str, lang: str) -> bytes:
        seen.append((text, lang))
        return text.encode()

    cache = await FillerCache.build(["en", "hi", "xx"], synth)
    assert set(cache.audio) == {"en", "hi"}
    assert len(seen) == len(FILLER_TEXTS["en"]) + len(FILLER_TEXTS["hi"])
    clip = cache.take("hi")
    assert clip is not None and clip.decode() in FILLER_TEXTS["hi"]
    assert cache.take("hi") is None
    assert cache.take("fr") is None


def test_turn_clock_filler_due_counts_from_real_end_of_speech() -> None:
    now = [100.0]
    clock = TurnClock(clock=lambda: now[0])
    assert not clock.filler_due(0.9)
    clock.mark_eos(ago_s=0.45)  # VAD reported the end 0.45 s late
    now[0] = 100.4
    assert not clock.filler_due(0.9)
    now[0] = 100.46
    assert clock.filler_due(0.9)
    clock.clear()
    assert not clock.filler_due(0.9)
    clock.mark_eos(ago_s=60.0)  # absurd lag is capped
    assert clock.eos_at == pytest.approx(100.46 - 2.0)


def test_pcm_frames_and_split_frame() -> None:
    frames = pcm_frames(bytes(16_000 * 2 // 10 + 10), 16_000)  # 100 ms + 5 samples
    assert len(frames) == 6 and all(f.samples_per_channel == 320 for f in frames)
    big = rtc.AudioFrame(bytes(24_000 * 2 // 5), 24_000, 1, 24_000 // 5)  # 200 ms
    assert [f.samples_per_channel for f in split_frame(big)] == [480] * 10


def test_with_language_appends_reply_language() -> None:
    assert with_language("Base.", "hi").endswith("Reply language: Hindi.")
    assert with_language("Base.", "fr").endswith("Reply language: fr.")


# ---------------------------------------------------------------- config


def test_voice_config_from_env_and_validation() -> None:
    cfg = VoiceConfig.from_env({"STT_PROVIDER": "vosk", "TTS_PROVIDER": "kokoro", "VOICE_LANGUAGES": "hi,en"})
    assert (cfg.stt_provider, cfg.tts_provider, cfg.default_language, cfg.stt_key) == (
        "vosk",
        "kokoro",
        "hi",
        "vosk",
    )
    assert stt_language(cfg) == "hi"
    assert stt_language(VoiceConfig()) is None  # whisper auto-detects
    assert VoiceConfig().stt_key == "faster_whisper/small"
    assert not VoiceConfig.from_env({"VOICE_PREEMPTIVE": "0"}).preemptive
    for bad in (
        {"STT_PROVIDER": "deepgram"},
        {"STT_MODEL": "large"},
        {"TTS_PROVIDER": "x"},
        {"VOICE_LANGUAGES": "en,fr"},
        {"VOICE_PIPELINE": "other"},
    ):
        with pytest.raises(VoiceConfigError):
            VoiceConfig.from_env(bad)
    with pytest.raises(VoiceConfigError):
        VoiceConfig(languages=("en",), default_language="hi")


def test_realtime_pipeline_refused_without_key() -> None:
    check_pipeline(VoiceConfig())  # cascaded needs nothing
    with pytest.raises(RealtimeUnavailableError, match="no key"):
        check_pipeline(VoiceConfig(pipeline="realtime"))
    with pytest.raises(RealtimeUnavailableError, match="not built"):
        check_pipeline(VoiceConfig(pipeline="realtime"), "k")


@pytest.mark.parametrize("combo", COMBOS)
def test_bench_rooms_round_trip(combo: object) -> None:
    from demo_agent.spikes.voice_bench import Combo

    assert isinstance(combo, Combo)
    room = combo.room("hi", "bench")
    assert ROOM_PATTERN.fullmatch(room)
    overrides = room_overrides(room)
    assert overrides["stt_provider"] == combo.stt and overrides["tts_provider"] == combo.tts
    assert overrides["default_language"] == "hi"
    assert VoiceConfig().with_overrides(**overrides).stt_provider == combo.stt


@pytest.mark.parametrize(
    "name",
    [
        "demo-room",
        "vb_vosk_na_piper_fr_x",
        "vb_vosk_na_piper_en_../x",
        "vb_rm_na_piper_en_1",
        "VB_vosk_na_piper_en_1",
    ],
)
def test_other_rooms_use_env_defaults(name: str) -> None:
    assert room_overrides(name) == {}


def test_metrics_payload_keeps_numbers_only() -> None:
    out = metrics_payload(
        "assistant", {"llm_node_ttft": 0.5, "text": "secret", "tts_node_ttfb": "x", "foo": 1}
    )
    assert out == {"type": "turn_metrics", "role": "assistant", "llm_node_ttft": 0.5}


# ---------------------------------------------------------------- LLM streaming


def test_think_filter_handles_split_tags() -> None:
    f = ThinkFilter()
    out = (
        "".join(f.feed(d) for d in ["Hel", "lo <thi", "nk>secret pl", "an</th", "ink> world", " <"])
        + f.flush()
    )
    assert out == "Hello  world <"
    g = ThinkFilter()
    assert g.feed("a<think>never closed") == "a" and g.flush() == ""


@respx.mock
async def test_ollama_stream_text() -> None:
    lines = [
        {"message": {"content": "Sure"}},
        {"message": {"content": ", here."}},
        {"done": True, "message": {}},
    ]
    respx.post("http://ollama.test/api/chat").respond(text="\n".join(json.dumps(x) for x in lines) + "\n")
    out = [t async for t in OllamaProvider("http://ollama.test").stream_text("ollama/m", MSGS)]
    assert "".join(out) == "Sure, here."
    body = json.loads(respx.calls.last.request.content)
    assert body["stream"] is True and "tools" not in body


@respx.mock
async def test_openai_compat_stream_text() -> None:
    chunks = [
        'data: {"choices":[{"delta":{"content":"Hi"}}]}',
        "",
        'data: {"choices":[{"delta":{}}]}',
        'data: {"choices":[{"delta":{"content":" there"}}]}',
        "data: [DONE]",
    ]
    respx.post("http://oai.test/v1/chat/completions").respond(text="\n".join(chunks))
    provider = OpenAICompatProvider("http://oai.test/v1", api_key="k")
    assert "".join([t async for t in provider.stream_text("openai/m", MSGS)]) == "Hi there"
    assert respx.calls.last.request.headers["authorization"] == "Bearer k"


@respx.mock
async def test_stream_errors_are_llm_errors() -> None:
    respx.post("http://ollama.test/api/chat").mock(side_effect=httpx.ConnectError("boom"))
    with pytest.raises(LlmError, match="ConnectError"):
        _ = [t async for t in OllamaProvider("http://ollama.test").stream_text("ollama/m", MSGS)]
    routing = RoutingProvider({})
    with pytest.raises(LlmError, match="no provider"):
        _ = [t async for t in routing.stream_text("x/m", MSGS)]


async def test_fake_and_routing_stream() -> None:
    fake = FakeLlmProvider([LlmResponse(text="One two three.", tool_calls=(), model="m")])
    routing = RoutingProvider({"fake": fake})
    assert [t async for t in routing.stream_text("fake/m", MSGS)] == ["One ", "two ", "three."]


async def test_provider_llm_bridge_streams_chunks() -> None:
    fake = FakeLlmProvider([LlmResponse(text="Hello there.", tool_calls=(), model="m")])
    bridge = ProviderLLM(fake, "fake/m")
    ctx = llm.ChatContext()
    ctx.add_message(role="system", content="sys")
    ctx.add_message(role="user", content="question")
    text = ""
    async with bridge.chat(chat_ctx=ctx) as stream:
        async for chunk in stream:
            text += chunk.delta.content or "" if chunk.delta else ""
    assert text == "Hello there."
    assert [m.role for m in fake.requests[0][1]] == ["system", "user"]
    assert (bridge.model, bridge.provider) == ("fake/m", "fake")


def test_to_provider_messages_drops_empty_and_maps_roles() -> None:
    ctx = llm.ChatContext()
    ctx.add_message(role="developer", content="rules")
    ctx.add_message(role="assistant", content="")
    ctx.add_message(role="user", content="hi")
    assert [(m.role, m.content) for m in to_provider_messages(ctx)] == [("system", "rules"), ("user", "hi")]


# ---------------------------------------------------------------- STT / TTS adapters


def test_to_pcm16_16k_resamples_and_downmixes() -> None:
    stereo = np.repeat(np.frombuffer(tone(0.1, 48_000), dtype=np.int16), 2)
    frame = rtc.AudioFrame(stereo.tobytes(), 48_000, 2, 4_800)
    out = to_pcm16_16k(frame)
    assert abs(len(out) // 2 - 1_600) <= 32
    mono16 = rtc.AudioFrame(tone(0.1, 16_000), 16_000, 1, 1_600)
    assert to_pcm16_16k([mono16]) == bytes(mono16.data)


async def test_local_stt_returns_final_transcript() -> None:
    engine = FakeSttEngine(script=[Transcript(text="show customers", language="en")])
    adapter = LocalSTT(engine, language=None)
    event = await adapter.recognize([rtc.AudioFrame(tone(0.5, 16_000), 16_000, 1, 8_000)])
    assert event.alternatives[0].text == "show customers"
    assert str(event.alternatives[0].language).startswith("en")
    adapter.set_language("hi")
    await adapter.recognize([rtc.AudioFrame(tone(0.1, 16_000), 16_000, 1, 1_600)])
    assert engine.calls[-1][1] == "hi"
    assert (adapter.model, adapter.provider) == ("fake", "local")


async def test_local_tts_synthesizes_and_prebuilds_fillers() -> None:
    engine = FakeTtsEngine()
    adapter = LocalTTS(engine, language="hi")
    frames = [ev.frame async for ev in adapter.synthesize("Hello")]
    total = sum(f.samples_per_channel for f in frames)
    expected = engine.sample_rate * 50 * 5 // 1000
    assert expected <= total < expected + engine.sample_rate // 5  # the emitter may pad its last frame
    assert engine.calls == [("Hello", "hi")]
    clip = await adapter.synthesize_pcm("Sure,", "en")
    assert len(clip) == engine.sample_rate * 50 * 5 // 1000 * 2
    assert (adapter.model, adapter.provider) == ("fake", "local")


# ---------------------------------------------------------------- bench helpers


def test_speech_timeline_start_and_stop() -> None:
    tl = SpeechTimeline()
    for t, level in [(1.00, 0), (1.02, 900), (1.04, 900), (1.06, 900), (1.50, 900)]:
        tl.add(t, level)
    assert tl.first_after(1.0) == 1.02 and tl.last() == 1.50
    assert tl.stop_after(1.0, now=2.0) == pytest.approx(1.08)  # gap 1.06 -> 1.50
    assert tl.stop_after(1.4, now=1.6) is None  # not yet silent long enough
    assert tl.stop_after(1.4, now=1.8) == pytest.approx(1.52)
    assert rms(b"") == 0.0


def test_trim_silence_and_percentile() -> None:
    rate = 16_000
    pcm = bytes(rate // 2) + tone(0.5, rate) + bytes(rate)
    trimmed = trim_silence(pcm, rate)
    assert abs(len(trimmed) - rate) <= 2 * 320 * 2  # 0.5 s of speech, frame-aligned
    assert trim_silence(bytes(rate), rate) == b""
    assert percentile([], 0.5) is None
    assert percentile([3, 1, 2], 0.5) == 2
    assert percentile([0, 10], 0.9) == pytest.approx(9.0)


def test_fill_breakdown_and_summary() -> None:
    row = fill_breakdown(
        TurnRow("c", "en", 0, ok=True, latency_ms=900.0, answer_ms=1500.0),
        [
            {"type": "filler"},
            {"type": "turn_metrics", "role": "user", "end_of_turn_delay": 0.45, "transcription_delay": 0.3},
            {"type": "llm", "ttft": 0.9},  # discarded preemptive generation
            {"type": "llm", "ttft": 0.2},
            {"type": "tts", "ttfb": 0.1},
            {"type": "tts", "ttfb": 0.5},
        ],
    )
    assert row.filler and (row.end_of_turn_ms, row.transcription_ms, row.llm_ttft_ms, row.tts_ttfb_ms) == (
        450.0,
        300.0,
        200.0,
        100.0,
    )
    table = summarize(
        [{**row.__dict__}, {**TurnRow("c", "en", 1, ok=False).__dict__}],
        [{"combo": "c", "lang": "en", "trial": 0, "ok": True, "stop_ms": 120.0, "error": ""}],
    )
    assert "| c | en | 1/2 | 900 | 900 | 1500 | 1500 | 1 | 450 | 300 | 200 | 100 |" in table
    assert "| c | en | 1/1 | 120 | 120 | 120 |" in table


# ---------------------------------------------------------------- review regressions


class FakeSession:
    def __init__(self) -> None:
        self.handlers: dict[str, Callable[[Any], None]] = {}

    def on(self, name: str) -> Callable[[Callable[[Any], None]], Callable[[Any], None]]:
        def register(fn: Callable[[Any], None]) -> Callable[[Any], None]:
            self.handlers[name] = fn
            return fn

        return register


@dataclass
class Final:
    transcript: str
    language: str | None
    is_final: bool = True


def wired(stt_language: str | None) -> tuple[FakeSession, VoiceState, LocalSTT]:
    tracker = LanguageTracker(("en", "hi"), "en")
    state = VoiceState(language=tracker.initial(), tracker=tracker)
    stt = LocalSTT(FakeSttEngine(script=[]), language=stt_language)
    tts = LocalTTS(FakeTtsEngine(), language="en")
    session = FakeSession()
    agent = DemoVoiceAgent("Base.", state, turn_taking_for("widget"), tts)
    wire_session(session, agent, state, stt, tts)  # type: ignore[arg-type]
    return session, state, stt


def test_auto_detect_stt_is_never_pinned_so_buyer_can_switch_back() -> None:
    session, state, stt = wired(stt_language=None)
    on_final = session.handlers["user_input_transcribed"]
    for text in ("नमस्ते जी", "कैसे हैं"):
        on_final(Final(text, "hi"))
    assert state.language.current == "hi" and stt.language is None
    for text in ("ok thanks", "show me reports"):
        on_final(Final(text, "en"))
    assert state.language.current == "en"


def test_fixed_language_stt_follows_switch_and_empty_finals_are_ignored() -> None:
    session, state, stt = wired(stt_language="en")
    on_final = session.handlers["user_input_transcribed"]
    on_final(Final("  ", "hi"))
    on_final(Final("", "hi"))
    assert state.language.current == "en"
    on_final(Final("क्या आप मुझे ग्राहकों की सूची दिखा सकते हैं", "hi"))
    assert state.language.current == "hi" and stt.language == "hi"


def test_speech_start_clears_stale_end_of_speech() -> None:
    session, state, _ = wired(stt_language=None)
    on_state = session.handlers["user_state_changed"]
    on_state(SimpleNamespace(old_state="speaking", new_state="listening", speech_timestamp=None))
    assert state.turn_clock.eos_at is not None
    on_state(SimpleNamespace(old_state="listening", new_state="speaking", speech_timestamp=None))
    assert state.turn_clock.eos_at is None


class FailingProvider(FakeLlmProvider):
    def __init__(self, after: list[str]) -> None:
        super().__init__([])
        self.after = after

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        for text in self.after:
            yield text
        raise LlmError("ollama unreachable")


@pytest.mark.parametrize(("partial", "retryable"), [([], True), (["Sure"], False)])
async def test_bridge_maps_llm_errors_to_livekit_api_errors(partial: list[str], retryable: bool) -> None:
    bridge = ProviderLLM(FailingProvider(partial), "fake/m")
    ctx = llm.ChatContext()
    ctx.add_message(role="user", content="hi")
    stream = bridge.chat(chat_ctx=ctx, conn_options=APIConnectOptions(max_retry=0, timeout=5))
    with pytest.raises(APIConnectionError) as info:
        async with stream:
            async for _ in stream:
                pass
    assert info.value.retryable is retryable


@respx.mock
async def test_ollama_stream_error_line_raises() -> None:
    lines = [{"message": {"content": "Hi"}}, {"error": "model not found"}]
    respx.post("http://ollama.test/api/chat").respond(text="\n".join(json.dumps(x) for x in lines))
    with pytest.raises(LlmError, match="model not found"):
        _ = [t async for t in OllamaProvider("http://ollama.test").stream_text("ollama/m", MSGS)]


def test_reply_language_goes_into_the_system_message_of_a_copy() -> None:
    ctx = llm.ChatContext()
    ctx.add_message(role="system", content="Base.")
    ctx.add_message(role="user", content="hi")
    out = with_reply_language(ctx, "hi")
    assert [m.text_content for m in out.messages()] == ["Base.\nReply language: Hindi.", "hi"]
    assert ctx.messages()[0].text_content == "Base."  # original untouched
    bare = llm.ChatContext()
    bare.add_message(role="user", content="hi")
    assert with_reply_language(bare, "en").messages()[0].text_content == "Reply language: English."
