"""The production agent brain of one session: `AgentLoop` with every `AgentServices` collaborator populated
(task 1.7; ADR 0016 decision 10, ADR 0030).

- speak -> the live conversation (captions, TTS queue with barge-in), emit -> the session event sink
- SpeechFilter with the will-confirm line of the reply language, ModelRouter(fast, strong, fallbacks)
- History, PlaybookMatcher/Runner over the session context's published playbooks with the configured embedder
- Qualification from the persona's fields, retrieved texts and end reason from the tools' SessionControl
- `execute` = `ToolDispatcher.execute` with a ToolContext (action executor, knowledge search, booking link)

Tool runs are shielded: a barge-in cancels the turn, but a browser action already started finishes, so the
browser state stays consistent (04-worker.md section 10 "keep the browser state"). Tool and observation calls
get spans; observations feed `observation_build_ms`.
"""

from __future__ import annotations

import asyncio
import contextlib
import time
from collections.abc import AsyncIterator, Awaitable, Callable, Mapping, Sequence
from dataclasses import dataclass
from typing import Any

import structlog

from demo_agent import contracts as c
from demo_agent.agent import prompts
from demo_agent.agent.history import History
from demo_agent.agent.lines import Lines, language_name, lines_for
from demo_agent.agent.loop import AgentLoop, AgentServices, LlmCall, Speak
from demo_agent.agent.playbooks import BrowserActions, PlaybookMatcher, PlaybookRunner
from demo_agent.agent.qualification import Qualification
from demo_agent.agent.routing import ModelRouter
from demo_agent.browser.observation import BuiltObservation
from demo_agent.i18n.claims import speech_filter_for
from demo_agent.knowledge.map_client import ProductMap
from demo_agent.knowledge.rag_client import MAX_TOP_K, MIN_TOP_K, RagClient
from demo_agent.providers.embeddings import EmbeddingProvider
from demo_agent.providers.llm import (
    DEFAULT_STREAM_IDLE_TIMEOUT_S,
    ChatMessage,
    LlmProvider,
    LlmResponse,
    StreamEvent,
    ToolCall,
    ToolSpec,
    guard_stream,
    stream_events,
)
from demo_agent.session.context import SessionContext
from demo_agent.session.recovery import CircuitBreaker, with_relogin
from demo_agent.telemetry.metrics import WorkerMetrics
from demo_agent.telemetry.turn_timing import TurnSpans
from demo_agent.tools import base as tb
from demo_agent.tools.dispatcher import ToolDispatcher
from demo_agent.tools.registry import BROWSER_TOOLS, for_channel

log = structlog.get_logger(__name__)

SETTLE_TIMEOUT_S = 10.0
FIRST_TOKEN_TIMEOUT_S = 4.0  # 04-worker.md section 14; the same budget as LlmGuard
TONES = {
    "friendly_professional": "warm, confident and concise",
    "formal": "polite, precise and formal",
    "casual": "relaxed, friendly and brief",
}


@dataclass(frozen=True)
class BrainSettings:
    fast_model: str
    strong_model: str
    fallback_models: tuple[str, ...] = ()
    max_steps: int = 8
    action_nudge: bool = True
    playbook_threshold: float = 0.82
    stream_idle_timeout_s: float = DEFAULT_STREAM_IDLE_TIMEOUT_S


class RagKnowledge:
    """`KnowledgeSearch` (tools/base.py) over the Core.Api search client (knowledge/rag_client.py)."""

    def __init__(self, client: RagClient) -> None:
        self._client = client

    async def search(self, query: str, top_k: int) -> Sequence[tb.KnowledgeChunk]:
        result = await self._client.search(query, max(MIN_TOP_K, min(MAX_TOP_K, top_k)))
        return [
            tb.KnowledgeChunk(
                chunk_id=str(ch.chunk_id),
                doc_title=ch.doc_title or ch.doc_uri,
                heading_path=ch.heading_path,
                text=ch.text,
                score=ch.score,
                source_url=ch.doc_uri,
            )
            for ch in result.results
        ]


class FirstTokenTimeout:
    """`LlmProvider` wrapper for the loop: no first streamed event within the budget raises TimeoutError.

    The loop treats that as a provider failure: the router's circuit breaker counts it and the next candidate
    (`LLM_FALLBACK_MODELS`) is tried (section 14 "retry once on fallback model"). Later events stream at
    model speed, but a gap longer than `idle_timeout_s` raises LlmStreamStalledError and a stream that ends
    without a final response with text or a tool call raises LlmStreamTruncatedError (both retryable
    LlmError). `recovery.LlmGuard` does the same for `stream_text` with its own fallbacks; the loop routes
    through `ModelRouter` instead, so only the timeout is applied here.
    """

    def __init__(
        self,
        inner: LlmProvider,
        timeout_s: float = FIRST_TOKEN_TIMEOUT_S,
        idle_timeout_s: float = DEFAULT_STREAM_IDLE_TIMEOUT_S,
    ) -> None:
        self._inner = inner
        self._timeout_s = timeout_s
        self._idle_timeout_s = idle_timeout_s

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        return await self._inner.complete(model, messages, tools)

    def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        return self._inner.stream_text(model, messages)

    async def stream(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> AsyncIterator[StreamEvent]:
        events = guard_stream(
            stream_events(self._inner, model, messages, tools), model, self._idle_timeout_s
        ).__aiter__()
        try:
            first = await asyncio.wait_for(anext(events), self._timeout_s)
        except StopAsyncIteration:
            return
        except TimeoutError:
            log.warning("llm.first_token_timeout", model=model, timeout_s=self._timeout_s)
            with contextlib.suppress(Exception):
                await events.aclose()  # type: ignore[attr-defined]
            raise
        yield first
        async for event in events:
            yield event


def _never_crashed() -> bool:
    return False


class ReloginBrowser:
    """`BrowserActions` with two section 14 recoveries.

    - Login expired mid-session: after an action that failed or changed the page, if the app shows its login
      page, sign in again silently and retry the action once (`recovery.with_relogin`). A failed re-login
      keeps the first result.
    - Browser crash: before an observation or action, and after an action, a crashed or closed page is
      recovered (`recover`: "One moment, reloading", new context with the saved login, last URL). The action
      that hit the crash is not replayed (it may have half run); the model sees its failed result and the
      fresh observation.
    """

    def __init__(
        self,
        inner: BrowserActions,
        login_expired: Callable[[], Awaitable[bool]],
        relogin: Callable[[], Awaitable[None]],
        crashed: Callable[[], bool] = _never_crashed,
        recover: Callable[[], Awaitable[None]] | None = None,
    ) -> None:
        self._inner = inner
        self._login_expired = login_expired
        self._relogin = relogin
        self._crashed = crashed
        self._recover = recover
        self.relogins = 0
        self.recoveries = 0

    async def recover_if_crashed(self) -> bool:
        """Recover a crashed browser; True when the browser is usable (it was fine, or it was recovered)."""
        try:
            crashed = self._crashed()
        except Exception:  # cannot even look at the page: treat as crashed
            crashed = True
        if not crashed:
            return True
        if self._recover is None:
            return False
        log.warning("browser.crashed")
        try:
            await self._recover()
        except Exception as exc:  # the next action fails and the model tells the buyer
            log.error("browser.recover_failed", reason=type(exc).__name__)
            return False
        self.recoveries += 1
        log.info("browser.recovered")
        return True

    async def observe(self, last_action: c.LastAction | None = None) -> BuiltObservation:
        await self.recover_if_crashed()
        return await self._inner.observe(last_action)

    async def execute(self, tool: str, raw_args: dict[str, Any]) -> c.ToolResult:
        await self.recover_if_crashed()
        try:
            result = await self._execute_with_relogin(tool, raw_args)
        except Exception:
            await self.recover_if_crashed()
            raise
        await self.recover_if_crashed()
        return result

    async def _execute_with_relogin(self, tool: str, raw_args: dict[str, Any]) -> c.ToolResult:
        first: list[c.ToolResult] = []
        relogin_failed = False

        async def action() -> c.ToolResult:
            if first and relogin_failed:
                return first[0]
            result = await self._inner.execute(tool, raw_args)
            first.append(result)
            return result

        async def expired() -> bool:
            result = first[-1]
            if result.ok and not result.page_changed:
                return False
            try:
                return await self._login_expired()
            except Exception as exc:  # the check itself failed: carry on with the result we have
                log.warning("login.check_failed", reason=type(exc).__name__)
                return False

        async def relogin() -> None:
            nonlocal relogin_failed
            try:
                await self._relogin()
                self.relogins += 1
            except Exception as exc:  # never fatal: the model sees the original result
                relogin_failed = True
                log.warning("login.relogin_failed", reason=type(exc).__name__)

        return await with_relogin(action, expired, relogin)


def persona_of(context: SessionContext) -> prompts.Persona:
    """The prompt persona: name, tone and the tenant's qualification fields (defaults when none are set)."""
    p = context.persona
    fields = tuple(prompts.QualificationField(f.key, f.question, f.required) for f in p.qualification_fields)
    return prompts.Persona(
        name=p.name,
        tone_description=TONES.get(p.tone, TONES["friendly_professional"]),
        qualification_fields=fields or prompts.Persona().qualification_fields,
    )


@dataclass
class BrainHooks:
    """What the brain needs from the live conversation."""

    speak: Speak
    emit: tb.EventSink
    lines: Callable[[], Lines]
    heard: Callable[[], str]
    on_llm_call: Callable[[LlmCall], None]


class Brain:
    """One session's agent: the loop, its tools and the per-language state."""

    def __init__(
        self,
        *,
        context: SessionContext,
        product_map: ProductMap,
        channel: str,
        browser: BrowserActions,
        llm: LlmProvider,
        settings: BrainSettings,
        hooks: BrainHooks,
        embedder: EmbeddingProvider | None = None,
        knowledge: tb.KnowledgeSearch | None = None,
        metrics: WorkerMetrics | None = None,
        spans: TurnSpans | None = None,
        language: str = "en",
        max_minutes: int = 30,
        meeting: tb.MeetingControls | None = None,
        extra_tools: Mapping[str, tb.ToolHandler] | None = None,
    ) -> None:
        self._browser = browser
        self.browser = browser
        self._metrics = metrics
        self._spans = spans
        self._inflight: asyncio.Future[c.ToolResult] | None = None
        self._calls = 0
        # Claims are also checked in the other persona languages (local money/percent/offer words, ADR 0039).
        self.speech_filter = speech_filter_for(language, context.persona.languages, channel=channel)
        self.qualification = Qualification(persona_of(context).qualification_fields)
        self.control = tb.SessionControl()
        tools = for_channel(channel)
        playbooks = [p.to_playbook() for p in context.map.playbooks]
        self.matcher: PlaybookMatcher | None = None
        runner: PlaybookRunner | None = None
        if playbooks and embedder is not None:
            self.matcher = PlaybookMatcher(playbooks, embedder, settings.playbook_threshold)
            runner = PlaybookRunner(
                browser=browser,
                emit=hooks.emit,
                llm=llm,
                fast_model=settings.fast_model,
                recovery_tools=for_channel(channel, BROWSER_TOOLS),
            )
        ctx = tb.ToolContext(
            browser=browser,
            emit=hooks.emit,
            control=self.control,
            qualification=self.qualification,
            knowledge=knowledge,
            booking=tb.StaticBookingLink(context.persona.booking_link),
            playbook_matcher=self.matcher,
            playbook_runner=runner,
            meeting=meeting,
        )
        self.dispatcher = ToolDispatcher(ctx, channel, model=settings.fast_model, extra_handlers=extra_tools)
        services = AgentServices(
            speak=hooks.speak,
            emit=hooks.emit,
            speech_filter=self.speech_filter,
            # The router's breaker feeds the `provider_circuit_open` gauge (ADR 0022).
            router=ModelRouter(
                settings.fast_model,
                settings.strong_model,
                settings.fallback_models,
                breaker=CircuitBreaker(metrics=metrics) if metrics is not None else CircuitBreaker(),
            ),
            history=History(llm, settings.fast_model),
            playbook_matcher=self.matcher,
            playbook_runner=runner,
            qualification=self.qualification,
            retrieved_texts=lambda: [ch.text for ch in self.control.retrieved],
            end_reason=lambda: self.control.end_reason,
            on_turn_start=self.control.new_turn,
            lines=hooks.lines,
            on_llm_call=hooks.on_llm_call,
            heard=hooks.heard,
        )
        prompt_ctx = prompts.PromptContext(
            product_map=product_map,
            tenant_name=context.tenant.name,
            channel=channel,
            persona=persona_of(context),
            reply_language_name=language_name(language),
            max_minutes=max_minutes,
        )
        self.loop = AgentLoop(
            FirstTokenTimeout(llm, idle_timeout_s=settings.stream_idle_timeout_s),
            tools,
            self.execute,
            self.observe,
            prompt_ctx,
            settings.fast_model,
            settings.strong_model,
            max_steps=settings.max_steps,
            action_nudge=settings.action_nudge,
            services=services,
        )

    def set_language(self, language: str) -> None:
        """Reply language, will-confirm line and fixed lines follow a mid-session switch."""
        self.loop.set_reply_language(language_name(language))
        self.speech_filter.set_will_confirm_line(lines_for(language).will_confirm)

    async def handle_turn(self, utterance: str) -> object:
        return await self.loop.handle_turn(utterance)

    def reply_interrupted(self, heard: str) -> None:
        self.loop.reply_interrupted(heard)

    async def prepare(self) -> None:
        """Embed the playbook intents once, at session start (a failure only means free-form turns)."""
        if self.matcher is None:
            return
        try:
            await self.matcher.prepare()
        except Exception as exc:
            log.warning("brain.playbooks_prepare_failed", reason=type(exc).__name__)

    async def execute(self, name: str, args: dict[str, Any]) -> c.ToolResult:
        """`AgentLoop.execute`: the dispatcher, shielded from turn cancellation, in a `tool.<name>` span."""
        await self.settle()
        self._calls += 1
        call = ToolCall(id=f"call_{self._calls}", name=name, arguments=args)
        task = asyncio.ensure_future(self._dispatch(call))
        self._inflight = task
        return await asyncio.shield(task)

    async def _dispatch(self, call: ToolCall) -> c.ToolResult:
        if self._spans is None:
            return await self.dispatcher.execute(call)
        with self._spans.stage(f"tool.{call.name}") as span:
            result = await self.dispatcher.execute(call)
            span.set_attribute("ok", result.ok)
            if result.error_code is not None:
                span.set_attribute("error_code", result.error_code.value)
            return result

    async def observe(self) -> str:
        """`AgentLoop.observe`: the action executor's observation, timed for `observation_build_ms`."""
        started = time.monotonic_ns()
        if self._spans is None:
            built = await self._browser.observe()
        else:
            with self._spans.stage("observe"):
                built = await self._browser.observe()
        if self._metrics is not None:
            self._metrics.observation_build((time.monotonic_ns() - started) / 1e6)
        return built.text

    async def settle(self, timeout_s: float = SETTLE_TIMEOUT_S) -> None:
        """Wait for a browser action that a cancelled turn left running (bounded)."""
        task, self._inflight = self._inflight, None
        if task is None or task.done():
            return
        with contextlib.suppress(Exception):
            await asyncio.wait_for(asyncio.shield(task), timeout_s)

    async def aclose(self) -> None:
        await self.settle(1.0)
        await self.loop.aclose()
