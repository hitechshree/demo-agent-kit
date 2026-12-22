"""Task 1.7 production voice path in-process: LiveKitVoice (real AgentSession + Silero VAD) driving the live
agent (AgentLoop with tools, fake LLM, fake browser), fake STT/TTS, paced microphone and speaker. No network.
"""

from __future__ import annotations

import asyncio
import time
from collections.abc import Callable
from pathlib import Path

import pytest
from livekit.plugins import silero

from demo_agent.providers.llm import FakeLlmProvider, LlmResponse, ToolCall
from demo_agent.spikes.voice_bench import read_wav
from demo_agent.voice.livekit_voice import LiveKitVoice, VoiceListener
from demo_agent.voice.loopback import PacedMicrophone, PacedSpeaker, SpeechTimeline
from demo_agent.voice.stt.base import LocalSTT, Transcript
from demo_agent.voice.stt.fake import FakeSttEngine
from demo_agent.voice.tts.base import LocalTTS
from demo_agent.voice.tts.fake import FakeTtsEngine
from demo_agent.voice.turn_taking import turn_taking_for
from tests.unit.live_fakes import live_rig

pytestmark = pytest.mark.integration
FIXTURES = Path(__file__).parent / "fixtures"
LONG = (
    "The reports page shows revenue by month, by rep and by region. You can pick a date range and compare "
    "periods. Every chart can be filtered, and totals update as you change the filters."
)


async def wait_for(check: Callable[[], object], limit_s: float = 10.0) -> None:
    deadline = time.monotonic() + limit_s
    while time.monotonic() < deadline:
        if check():
            return
        await asyncio.sleep(0.05)
    raise AssertionError("condition not met in time")


async def test_voice_turn_runs_the_loop_with_a_tool_then_barge_in_cuts_it() -> None:
    speech, _ = read_wav(FIXTURES / "speech_en.wav")
    interrupt, _ = read_wav(FIXTURES / "interrupt_en.wav")
    llm = FakeLlmProvider(
        script=[
            LlmResponse(
                text="Opening the reports.",
                tool_calls=(ToolCall(id="1", name="click", arguments={"element_id": 1}),),
                model="fast/m",
            ),
            LlmResponse(text=LONG, tool_calls=(), model="fast/m"),
            LlmResponse(text="Sure, go ahead.", tool_calls=(), model="fast/m"),
        ]
    )
    timeline = SpeechTimeline()
    mic = PacedMicrophone(16_000)
    tts = LocalTTS(FakeTtsEngine(), language="en")
    speaker = PacedSpeaker(tts.sample_rate, timeline)
    built: list[LiveKitVoice] = []

    async def factory(listener: VoiceListener) -> LiveKitVoice:
        turn = turn_taking_for("widget")
        stt = LocalSTT(
            FakeSttEngine(
                script=[
                    Transcript(text="Can you show me the reports?", language="en"),
                    Transcript(text="Wait, stop, I have a question.", language="en"),
                ]
            )
        )
        voice = LiveKitVoice(
            stt_engine=stt,
            tts_engine=tts,
            vad_model=silero.VAD.load(min_speech_duration=0.08, min_silence_duration=0.45),
            turn=turn,
            turn_detection=None,
            listener=listener,
            aec_warmup=False,
        )
        voice.session.input.audio = mic
        voice.session.output.audio = speaker
        built.append(voice)
        return voice

    rig = await live_rig(llm, voice=None, languages=("en",), voice_factory=factory)
    try:
        _, eos = await mic.say(speech)
        await wait_for(lambda: timeline.first_after(eos) is not None)
        first = timeline.first_after(eos)
        assert first is not None and first - eos < 3.0
        await wait_for(lambda: len(llm.requests) >= 2)
        assert rig.browser.executed == [("click", {"element_id": 1})]
        await asyncio.sleep(1.0)  # the long answer is playing
        start, _ = await mic.say(interrupt)
        await wait_for(lambda: rig.recorder.of("utterance.interrupted"), 4.0)
        cut = next((t for t in speaker.cleared_at if t >= start), None)
        assert cut is not None and cut - start < 1.5
        await wait_for(lambda: any(e.payload.get("text") == "Sure, go ahead." for e in rig.recorder.events))
        (latency, *_) = rig.recorder.of("turn.latency")
        assert latency.payload["total_ms"] < 3000
        assert {m["speaker"] for m in rig.data.topic("captions")} == {"visitor", "agent"}
    finally:
        await rig.agent.aclose()
        await speaker.aclose()
