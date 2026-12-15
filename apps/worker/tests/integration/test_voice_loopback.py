"""Full cascaded voice session in-process: real Silero VAD and LiveKit AgentSession, fake STT/LLM/TTS.

No network, no paid calls (hard rule 11). Speech clips are two short synthesized buyer lines.
"""

from __future__ import annotations

import asyncio
import time
from collections.abc import AsyncIterator, Sequence
from dataclasses import dataclass
from pathlib import Path

import pytest
from livekit.agents import AgentSession
from livekit.plugins import silero

from demo_agent.providers.llm import ChatMessage, FakeLlmProvider, LlmResponse, ToolSpec
from demo_agent.spikes.voice_bench import read_wav
from demo_agent.voice.cascaded import DemoVoiceAgent, VoiceState, build_session, wire_session
from demo_agent.voice.fillers import FillerCache
from demo_agent.voice.language import LanguageTracker
from demo_agent.voice.llm_bridge import ProviderLLM
from demo_agent.voice.loopback import PacedMicrophone, PacedSpeaker, SpeechTimeline
from demo_agent.voice.stt.base import LocalSTT, Transcript
from demo_agent.voice.stt.fake import FakeSttEngine
from demo_agent.voice.tts.base import LocalTTS
from demo_agent.voice.tts.fake import FakeTtsEngine
from demo_agent.voice.turn_taking import turn_taking_for

pytestmark = pytest.mark.integration
FIXTURES = Path(__file__).parent / "fixtures"
LONG_ANSWER = (
    "The reports page shows revenue by month, by rep and by region. You can pick a date range and compare "
    "periods. Every chart can be filtered, and totals update as you change the filters."
)


@dataclass
class SlowProvider:
    """Waits before the first token, like a cold local model."""

    inner: FakeLlmProvider
    delay_s: float

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        return await self.inner.complete(model, messages, tools)

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        await asyncio.sleep(self.delay_s)
        async for text in self.inner.stream_text(model, messages):
            yield text


@dataclass
class Rig:
    mic: PacedMicrophone
    speaker: PacedSpeaker
    timeline: SpeechTimeline
    llm: FakeLlmProvider
    state: VoiceState
    fillers_played: list[float]

    async def first_audio_after(self, t0: float, limit_s: float = 8.0) -> float:
        deadline = time.monotonic() + limit_s
        while time.monotonic() < deadline:
            if (t := self.timeline.first_after(t0)) is not None:
                return t
            await asyncio.sleep(0.02)
        raise AssertionError("agent never spoke")


async def start_rig(
    replies: list[str], transcripts: list[str], llm_delay_s: float = 0.0
) -> tuple[Rig, tuple[AgentSession[None], PacedSpeaker]]:
    turn = turn_taking_for("widget")
    fake_llm = FakeLlmProvider([LlmResponse(text=r, tool_calls=(), model="fake/m") for r in replies])
    provider = SlowProvider(fake_llm, llm_delay_s)
    stt = LocalSTT(FakeSttEngine(script=[Transcript(text=t, language="en") for t in transcripts]))
    tts = LocalTTS(FakeTtsEngine(), language="en")
    tracker = LanguageTracker(("en",), "en")
    state = VoiceState(
        language=tracker.initial(),
        tracker=tracker,
        base_instructions="You are a test agent.",
        fillers=await FillerCache.build(["en"], tts.synthesize_pcm),
    )
    agent = DemoVoiceAgent("You are a test agent.", state, turn, tts)
    session = build_session(
        stt_engine=stt,
        llm_engine=ProviderLLM(provider, "fake/m"),
        tts_engine=tts,
        vad_model=silero.VAD.load(min_speech_duration=0.08, min_silence_duration=0.45),
        turn=turn,
        turn_detection=None,  # VAD endpointing; the model-based detector is measured in the spike
        preemptive=False,
        aec_warmup=False,
    )
    wire_session(session, agent, state, stt, tts)
    timeline = SpeechTimeline()
    mic = PacedMicrophone(16_000)
    speaker = PacedSpeaker(tts.sample_rate, timeline)
    fillers: list[float] = []
    state.on_filler = lambda _seconds: fillers.append(time.monotonic())
    session.input.audio = mic
    session.output.audio = speaker
    await session.start(agent=agent)
    return Rig(mic, speaker, timeline, fake_llm, state, fillers), (session, speaker)


async def stop_rig(handles: tuple[AgentSession[None], PacedSpeaker]) -> None:
    session, speaker = handles
    await session.aclose()
    await speaker.aclose()


async def test_turn_then_barge_in() -> None:
    speech, _ = read_wav(FIXTURES / "speech_en.wav")
    interrupt, _ = read_wav(FIXTURES / "interrupt_en.wav")
    rig, handles = await start_rig(
        [LONG_ANSWER, "Sure, go ahead."], ["Can you show me the reports?", "Wait, stop, I have a question."]
    )
    try:
        _, eos = await rig.mic.say(speech)
        first = await rig.first_audio_after(eos)
        assert first - eos < 3.0, f"first audio {first - eos:.2f}s after end of speech"
        sent = rig.llm.requests[0][1]
        assert [m.content for m in sent if m.role == "user"][-1] == "Can you show me the reports?"
        assert sent[0].role == "system" and sent[0].content.endswith("\nReply language: English.")

        await asyncio.sleep(1.0)  # the long answer (~8 s of fake audio) is playing
        start, _ = await rig.mic.say(interrupt)
        await asyncio.sleep(2.5)
        cut = next((t for t in rig.speaker.cleared_at if t >= start), None)
        assert cut is not None, "agent kept talking over the buyer"
        heard_until = rig.timeline.stop_after(start, time.monotonic())
        assert heard_until is not None and heard_until <= cut + 0.05  # nothing played after the cut
        stop = cut
        # VAD needs min_interruption_duration (0.5 s) of speech; the cut itself is immediate.
        assert stop - start < 1.5, f"stopped {stop - start:.2f}s after the buyer started talking"
        assert len(rig.llm.requests) >= 1
    finally:
        await stop_rig(handles)


async def test_filler_plays_when_llm_is_slow() -> None:
    speech, _ = read_wav(FIXTURES / "speech_en.wav")
    rig, handles = await start_rig(["Here you go."], ["Can you show me the customer list?"], llm_delay_s=2.5)
    try:
        _, eos = await rig.mic.say(speech)
        first = await rig.first_audio_after(eos)
        assert rig.fillers_played, "no filler while the LLM was slow"
        # The filler is due 0.9 s after end of speech (+ VAD silence detection), far before the answer.
        assert first - eos < 2.5
        await asyncio.sleep(4.0)
        assert len(rig.fillers_played) == 1  # at most one filler per turn
    finally:
        await stop_rig(handles)
