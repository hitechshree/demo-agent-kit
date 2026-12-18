"""Fakes for the live-session tests (task 1.7): voice output, data channel, event recorder, rig builder."""

from __future__ import annotations

import asyncio
import json
from collections.abc import Mapping
from dataclasses import dataclass, field
from typing import Any

from opentelemetry.sdk.metrics import MeterProvider
from opentelemetry.sdk.metrics.export import InMemoryMetricReader
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import SimpleSpanProcessor
from opentelemetry.sdk.trace.export.in_memory_span_exporter import InMemorySpanExporter

from demo_agent.contracts.models import AssignSession, EndReason, EventActor, SessionEventType
from demo_agent.providers.embeddings import FakeEmbeddings
from demo_agent.providers.llm import LlmProvider
from demo_agent.session.brain import BrainSettings
from demo_agent.session.context import SessionContext
from demo_agent.session.costs import UsageMeter
from demo_agent.session.live_agent import AgentSetup, LiveAgent, LiveSettings, Providers, start_live_agent
from demo_agent.session.recovery import IdleTracker
from demo_agent.telemetry.metrics import WorkerMetrics
from demo_agent.telemetry.turn_timing import TurnSpans
from demo_agent.voice.livekit_voice import VoiceListener
from tests.unit.brain_fakes import FakeBrowser, built, element
from tests.unit.conftest import assignment_dict, context_dict


class FakePlayback:
    def __init__(self, text: str, clip: bool) -> None:
        self.text = text
        self.clip = clip
        self._done = asyncio.Event()
        self._interrupted = False

    @property
    def interrupted(self) -> bool:
        return self._interrupted

    def done(self) -> bool:
        return self._done.is_set()

    async def wait(self) -> None:
        await self._done.wait()

    def finish(self, interrupted: bool = False) -> None:
        if not self._done.is_set():
            self._interrupted = interrupted
            self._done.set()


@dataclass
class FakeVoice:
    """Plays every utterance at once (`auto_play`) or keeps it playing until `barge_in`/`stop`."""

    listener: VoiceListener | None = None
    auto_play: bool = True
    provider: str = "fake-tts"
    said: list[FakePlayback] = field(default_factory=list)
    stops: int = 0
    languages: list[str] = field(default_factory=list)
    started: bool = False
    closed: bool = False
    fail_say: bool = False

    def say(self, text: str, clip: bytes | None = None) -> FakePlayback:
        if self.fail_say:
            raise RuntimeError("tts down")
        playback = FakePlayback(text, clip is not None)
        self.said.append(playback)
        asyncio.get_running_loop().call_soon(self._start, playback)
        return playback

    def _start(self, playback: FakePlayback) -> None:
        if playback.done():
            return
        if self.listener is not None:
            self.listener.on_audio_started(playback.clip)
        if self.auto_play:
            playback.finish()

    def stop(self) -> None:
        self.stops += 1
        for playback in self.said:
            playback.finish(interrupted=True)

    def barge_in(self) -> None:
        """LiveKit interrupted the playing utterance because the buyer talked."""
        playing = next((p for p in self.said if not p.done()), None)
        if playing is not None:
            playing.finish(interrupted=True)
        if self.listener is not None:
            self.listener.on_barge_in()

    def set_language(self, language: str) -> None:
        self.languages.append(language)

    async def synthesize(self, text: str, language: str) -> bytes:
        return b"\x01\x00" * 160

    async def start(self) -> None:
        self.started = True

    async def aclose(self) -> None:
        self.closed = True

    def texts(self, clips: bool = False) -> list[str]:
        return [p.text for p in self.said if p.clip == clips]


@dataclass
class FakeData:
    sent: list[tuple[str, dict[str, Any]]] = field(default_factory=list)

    async def publish(self, topic: str, payload: bytes) -> None:
        self.sent.append((topic, json.loads(payload)))

    def topic(self, name: str) -> list[dict[str, Any]]:
        return [m for t, m in self.sent if t == name]


@dataclass
class Recorded:
    type: str
    actor: EventActor
    payload: dict[str, Any]
    turn_id: str | None
    latency_ms: int | None


@dataclass
class FakeRecorder:
    events: list[Recorded] = field(default_factory=list)

    def __call__(
        self,
        event_type: SessionEventType,
        actor: EventActor,
        payload: Mapping[str, Any],
        *,
        turn_id: str | None = None,
        latency_ms: int | None = None,
    ) -> object:
        self.events.append(Recorded(event_type.value, actor, dict(payload), turn_id, latency_ms))
        return None

    def of(self, event_type: str) -> list[Recorded]:
        return [e for e in self.events if e.type == event_type]


def metrics_pair() -> tuple[WorkerMetrics, InMemoryMetricReader]:
    reader = InMemoryMetricReader()
    return WorkerMetrics(MeterProvider(metric_readers=[reader]).get_meter("test")), reader


def metric_points(reader: InMemoryMetricReader) -> dict[str, list[Any]]:
    data = reader.get_metrics_data()
    out: dict[str, list[Any]] = {}
    if data is None:
        return out
    for rm in data.resource_metrics:
        for sm in rm.scope_metrics:
            for m in sm.metrics:
                out.setdefault(m.name, []).extend(m.data.data_points)
    return out


def spans_pair() -> tuple[TurnSpans, InMemorySpanExporter]:
    exporter = InMemorySpanExporter()
    provider = TracerProvider()
    provider.add_span_processor(SimpleSpanProcessor(exporter))
    return TurnSpans(provider.get_tracer("test")), exporter


def screen() -> Any:
    return built("http://fixture:4000/", element(1, "link", "Reports"), element(2, "button", "Export"))


@dataclass
class LiveRig:
    agent: LiveAgent
    voice: FakeVoice | None
    data: FakeData
    recorder: FakeRecorder
    browser: FakeBrowser
    usage: UsageMeter
    ended: list[EndReason]
    reader: InMemoryMetricReader
    exporter: InMemorySpanExporter

    @property
    def conversation(self) -> Any:
        return self.agent.conversation

    async def idle(self) -> None:
        """Let queued callbacks and the current turn finish."""
        for _ in range(5):
            await asyncio.sleep(0)
        turn = self.conversation._turn
        if turn is not None and turn.task is not None:
            await asyncio.gather(turn.task, return_exceptions=True)
        for _ in range(5):
            await asyncio.sleep(0)


async def live_rig(
    llm: LlmProvider,
    *,
    voice: FakeVoice | None = None,
    persona: dict[str, Any] | None = None,
    languages: tuple[str, ...] = ("en", "hi"),
    fallbacks: tuple[str, ...] = (),
    filler_after_s: float = 0.9,
    playbooks: list[dict[str, Any]] | None = None,
    relogin: tuple[Any, Any] | None = None,
    crash: tuple[Any, Any] | None = None,
    channel: str = "widget",
    voice_factory: Any = None,
) -> LiveRig:
    ctx = context_dict()
    ctx["persona"].update(persona or {"languages": ["en", "hi"], "booking_link": "https://cal.test/eva"})
    ctx["map"]["playbooks"] = playbooks or []
    ctx["session"]["channel"] = channel
    context = SessionContext.model_validate(ctx)
    assignment = AssignSession.model_validate(assignment_dict(channel=channel))
    recorder = FakeRecorder()
    browser = FakeBrowser(screen())
    usage = UsageMeter()
    metrics, reader = metrics_pair()
    spans, exporter = spans_pair()
    ended: list[EndReason] = []

    async def factory(listener: VoiceListener) -> FakeVoice:
        assert voice is not None
        voice.listener = listener
        return voice

    setup = AgentSetup(
        assignment=assignment,
        context=context,
        product_map=context.product_map(),
        browser=browser,
        record=recorder,
        usage=usage,
        **({"login_expired": relogin[0], "relogin": relogin[1]} if relogin else {}),
        **({"browser_crashed": crash[0], "recover_browser": crash[1]} if crash else {}),
    )
    agent = await start_live_agent(
        setup,
        LiveSettings(
            brain=BrainSettings("fast/m", "strong/m", fallbacks, max_steps=4),
            voice_languages=languages,
            filler_after_s=filler_after_s,
        ),
        Providers(
            llm=llm,
            embedder=FakeEmbeddings(),
            voice=voice_factory or (factory if voice is not None else None),
            metrics=metrics,
            spans=spans,
        ),
        data=FakeData(),
        idle=IdleTracker(),
        request_end=ended.append,
    )
    data = agent.conversation._data
    assert isinstance(data, FakeData)
    await asyncio.sleep(0)
    return LiveRig(agent, voice, data, recorder, browser, usage, ended, reader, exporter)
