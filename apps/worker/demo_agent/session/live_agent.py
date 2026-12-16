"""Assembly of the live agent of one session: events, conversation, brain and voice (task 1.7, ADR 0030).

The lifecycle calls `MediaRunner.start_agent(AgentSetup)` once the room is joined (still inside the
`assigned` budget, 04-worker.md section 1 "start agent"). Everything provider-specific arrives as a factory,
so the whole assembly runs in tests with fakes (fake LLM, fake browser, fake room, fake voice).
"""

from __future__ import annotations

import asyncio
import contextlib
from collections.abc import Awaitable, Callable, Coroutine, Mapping
from dataclasses import dataclass, field
from typing import Any, Protocol

import structlog

from demo_agent.agent.playbooks import BrowserActions
from demo_agent.contracts.models import AssignSession, EndReason
from demo_agent.knowledge.map_client import ProductMap
from demo_agent.providers.embeddings import EmbeddingProvider
from demo_agent.providers.llm import LlmProvider
from demo_agent.session.agent_events import EventRecorder, SessionEventSink
from demo_agent.session.brain import Brain, BrainHooks, BrainSettings, ReloginBrowser
from demo_agent.session.context import SessionContext
from demo_agent.session.conversation import (
    Conversation,
    ConversationConfig,
    DataLink,
    VoiceOutput,
    supported_languages,
)
from demo_agent.session.costs import UsageMeter
from demo_agent.session.recovery import IdleTracker, TtsHealth, reconnect
from demo_agent.telemetry.metrics import WorkerMetrics
from demo_agent.telemetry.turn_timing import TurnSpans
from demo_agent.tools.base import KnowledgeSearch, MeetingControls, ToolHandler
from demo_agent.voice.language import base_language
from demo_agent.voice.livekit_voice import VoiceListener

log = structlog.get_logger(__name__)


async def _never_expired() -> bool:
    return False


async def _no_relogin() -> None:
    return None


def _never_crashed() -> bool:
    return False


Say = Callable[[str], Awaitable[None]]


@dataclass
class AgentSetup:
    """What the lifecycle hands the media runner once the browser is signed in and the room is joined."""

    assignment: AssignSession
    context: SessionContext
    product_map: ProductMap
    browser: BrowserActions
    record: EventRecorder
    usage: UsageMeter = field(default_factory=UsageMeter)
    login_expired: Callable[[], Awaitable[bool]] = _never_expired
    relogin: Callable[[], Awaitable[None]] = _no_relogin
    browser_crashed: Callable[[], bool] = _never_crashed
    recover_browser: Callable[[Say], Awaitable[None]] | None = None
    # Meeting sessions (session/meeting_runner.py, ADR 0038): the meeting tools' controls and session-bound
    # tool handlers (`present_slides`).
    meeting: MeetingControls | None = None
    extra_tools: Mapping[str, ToolHandler] = field(default_factory=dict)


class StartableVoice(VoiceOutput, Protocol):
    async def start(self) -> None: ...

    async def aclose(self) -> None: ...


VoiceFactory = Callable[[VoiceListener], Awaitable[StartableVoice]]


@dataclass(frozen=True)
class LiveSettings:
    brain: BrainSettings
    voice_languages: tuple[str, ...] = ("en",)
    filler_after_s: float = 0.9


@dataclass(frozen=True)
class Providers:
    llm: LlmProvider
    embedder: EmbeddingProvider | None = None
    knowledge: KnowledgeSearch | None = None
    voice: VoiceFactory | None = None
    metrics: WorkerMetrics | None = None
    spans: TurnSpans | None = None


class LiveAgent:
    """The running agent: say fixed lines, receive data packets, close."""

    def __init__(self, conversation: Conversation, brain: Brain, voice: StartableVoice | None) -> None:
        self.conversation = conversation
        self.brain = brain
        self.voice = voice
        self._tasks: set[asyncio.Task[Any]] = set()

    def background(self, work: Coroutine[Any, Any, Any]) -> None:
        task = asyncio.ensure_future(work)
        self._tasks.add(task)
        task.add_done_callback(self._tasks.discard)

    async def say(self, text: str, *, closing: bool = False) -> None:
        await self.conversation.say_line(text, closing=closing)

    async def on_data(self, topic: str, payload: bytes) -> None:
        await self.conversation.on_data(topic, payload)

    async def aclose(self) -> None:
        await self.conversation.aclose()
        for task in list(self._tasks):
            task.cancel()
        if self._tasks:
            await asyncio.gather(*self._tasks, return_exceptions=True)
        await self.brain.aclose()
        if self.voice is not None:
            with contextlib.suppress(Exception):
                await self.voice.aclose()


def _bind_recover(
    recover: Callable[[Say], Awaitable[None]] | None, say: Say
) -> Callable[[], Awaitable[None]] | None:
    """The lifecycle's browser recovery, speaking "One moment, reloading" through the conversation."""
    if recover is None:
        return None

    async def run() -> None:
        await recover(say)

    return run


def session_language(context: SessionContext, languages: tuple[str, ...]) -> str:
    """The session's language when the voice can speak it, else the persona default, else the first."""
    for candidate in (context.session.language, context.persona.default_language):
        lang = base_language(candidate)
        if lang in languages:
            return lang
    return languages[0]


async def start_live_agent(
    setup: AgentSetup,
    settings: LiveSettings,
    providers: Providers,
    *,
    data: DataLink,
    idle: IdleTracker | None = None,
    request_end: Callable[[EndReason], None] | None = None,
) -> LiveAgent:
    languages = supported_languages(setup.context.persona.languages, settings.voice_languages)
    language = session_language(setup.context, languages)
    ordered = (language, *[lang for lang in languages if lang != language])
    holder: dict[str, Conversation] = {}

    def ui(topic: str, message: dict[str, Any]) -> None:
        if (conversation := holder.get("c")) is not None:
            conversation.publish_soon(topic, message)

    sink = SessionEventSink(setup.record, ui=ui)
    channel = setup.assignment.channel.value
    conversation = Conversation(
        ConversationConfig(
            channel=channel,
            languages=ordered,
            default_language=language,
            filler_after_s=settings.filler_after_s,
        ),
        data=data,
        events=sink,
        usage=setup.usage,
        metrics=providers.metrics,
        spans=providers.spans,
        idle=idle,
        tts_health=TtsHealth(),
        request_end=request_end,
    )
    holder["c"] = conversation
    brain = Brain(
        context=setup.context,
        product_map=setup.product_map,
        channel=channel,
        browser=ReloginBrowser(
            setup.browser,
            setup.login_expired,
            setup.relogin,
            crashed=setup.browser_crashed,
            recover=_bind_recover(setup.recover_browser, conversation.say_line),
        ),
        llm=providers.llm,
        settings=settings.brain,
        hooks=BrainHooks(
            speak=conversation.speak,
            emit=sink,
            lines=conversation.lines,
            heard=conversation.heard,
            on_llm_call=conversation.on_llm_call,
        ),
        embedder=providers.embedder,
        knowledge=providers.knowledge,
        metrics=providers.metrics,
        spans=providers.spans,
        language=language,
        max_minutes=setup.assignment.limits.max_minutes,
        meeting=setup.meeting,
        extra_tools=setup.extra_tools,
    )
    conversation.attach(brain)
    voice: StartableVoice | None = None
    if providers.voice is not None:
        factory = providers.voice

        async def open_voice() -> StartableVoice:
            built = await factory(conversation)
            await built.start()
            return built

        try:  # section 14: reconnect with backoff (0.2, 0.5, 1, 2 s); without voice the session is text-only
            voice = await reconnect(open_voice, "voice")
        except Exception as exc:
            log.error("voice.unavailable", reason=type(exc).__name__)
            conversation.on_tts_error()
        else:
            conversation.attach_voice(voice)
    agent = LiveAgent(conversation, brain, voice)
    conversation.start()
    agent.background(brain.prepare())
    log.info("live_agent.started", channel=channel, language=language, voice=voice is not None)
    return agent
