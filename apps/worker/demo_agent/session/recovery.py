"""Errors and recovery (04-worker.md section 14). Pure, injectable pieces; the live session wires them in.

| Failure | Piece |
| LLM first token > 4 s | `LlmGuard.stream` / `LlmGuard.complete`: one retry on the next model of the tier |
| LLM 5xx/429 | `CircuitBreaker` per provider (5 failures in 30 s), skipped while open |
| STT/TTS disconnect | `reconnect` with backoff 0.2, 0.5, 1, 2 s; `TtsHealth` -> captions only after 5 s down
|
| Browser crash | `recover_browser`: relaunch, restore storage state, last URL, "One moment, reloading" |
| Login expired | `with_relogin`: re-login silently, retry the action once |
| Buyer silent | `IdleTracker`: prompt at 60 s, end (`idle`) at 180 s |
| Abuse | `AbuseTracker`: one warning, then end (`abuse`); 3 off-topic attempts count as abuse |
"""

from __future__ import annotations

import asyncio
import time
from collections import deque
from collections.abc import AsyncIterator, Awaitable, Callable, Sequence
from dataclasses import dataclass, field
from enum import StrEnum

import structlog

from demo_agent.providers.llm import (
    DEFAULT_STREAM_IDLE_TIMEOUT_S,
    ChatMessage,
    LlmError,
    LlmProvider,
    LlmResponse,
    ToolSpec,
    guard_text_stream,
    split_model_id,
)
from demo_agent.telemetry.metrics import WorkerMetrics, worker_metrics

log = structlog.get_logger(__name__)

Clock = Callable[[], float]
RECONNECT_DELAYS_S = (0.2, 0.5, 1.0, 2.0)
RELOAD_LINE = "One moment, reloading."
APOLOGY_LINE = "Sorry, I lost my train of thought there. Could you say that again?"


class LlmUnavailableError(RuntimeError):
    """Every model tried failed or timed out; the caller apologises and asks the buyer to repeat."""


class CircuitBreaker:
    """Opens a provider after `threshold` failures within `window_s`; closes again `cooldown_s` later."""

    def __init__(
        self,
        threshold: int = 5,
        window_s: float = 30.0,
        cooldown_s: float = 30.0,
        clock: Clock = time.monotonic,
        metrics: WorkerMetrics | None = None,
    ) -> None:
        self._metrics = metrics or worker_metrics()
        self._threshold = threshold
        self._window_s = window_s
        self._cooldown_s = cooldown_s
        self._clock = clock
        self._failures: dict[str, deque[float]] = {}
        self._open_until: dict[str, float] = {}

    def is_open(self, provider: str) -> bool:
        until = self._open_until.get(provider)
        if until is None:
            return False
        if self._clock() >= until:
            del self._open_until[provider]
            self._failures.pop(provider, None)
            self._metrics.circuit(provider, False)
            return False
        return True

    def failure(self, provider: str) -> None:
        now = self._clock()
        recent = self._failures.setdefault(provider, deque())
        recent.append(now)
        while recent and now - recent[0] > self._window_s:
            recent.popleft()
        if len(recent) >= self._threshold:
            self._open_until[provider] = now + self._cooldown_s
            self._metrics.circuit(provider, True)
            log.warning("llm.circuit_open", provider=provider)

    def success(self, provider: str) -> None:
        self._failures.pop(provider, None)


@dataclass
class LlmGuard:
    """First-token timeout with one retry on a fallback, through the breaker. `fallbacks` are tried in
    order."""

    provider: LlmProvider
    breaker: CircuitBreaker = field(default_factory=CircuitBreaker)
    first_token_timeout_s: float = 4.0
    stream_idle_timeout_s: float = DEFAULT_STREAM_IDLE_TIMEOUT_S
    fallbacks: Sequence[str] = ()
    metrics: WorkerMetrics = field(default_factory=worker_metrics)

    def _candidates(self, model: str) -> list[str]:
        ordered = [model, *[m for m in self.fallbacks if m != model]]
        usable = [m for m in ordered if not self.breaker.is_open(split_model_id(m)[0])]
        return usable[:2]  # the model plus one retry

    def _failed(self, model: str, exc: BaseException) -> None:
        self.breaker.failure(split_model_id(model)[0])
        log.warning("llm.failed", model=model, reason=type(exc).__name__)

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        for candidate in self._candidates(model):
            try:
                response = await asyncio.wait_for(
                    self.provider.complete(candidate, messages, tools), self.first_token_timeout_s
                )
            except (TimeoutError, LlmError) as exc:
                self._failed(candidate, exc)
                continue
            self.breaker.success(split_model_id(candidate)[0])
            return response
        raise LlmUnavailableError("no model answered in time")

    async def stream(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        """Text deltas; the first-token timeout applies to the first delta (failing over to a fallback), later
        gaps longer than `stream_idle_timeout_s` raise LlmStreamStalledError; an empty stream fails over."""
        for candidate in self._candidates(model):
            stream = guard_text_stream(
                self.provider.stream_text(candidate, messages), candidate, self.stream_idle_timeout_s
            ).__aiter__()
            asked = time.monotonic_ns()
            try:
                first = await asyncio.wait_for(anext(stream), self.first_token_timeout_s)
            except StopAsyncIteration:
                self.breaker.success(split_model_id(candidate)[0])
                return
            except (TimeoutError, LlmError) as exc:
                self._failed(candidate, exc)
                await _close(stream)
                continue
            self.breaker.success(split_model_id(candidate)[0])
            self.metrics.llm_first_token(candidate, (time.monotonic_ns() - asked) / 1e6)
            yield first
            async for delta in stream:
                yield delta
            return
        raise LlmUnavailableError("no model answered in time")


async def _close(stream: AsyncIterator[str]) -> None:
    aclose = getattr(stream, "aclose", None)
    if aclose is not None:
        try:
            await aclose()
        except Exception as exc:  # closing a failed stream must not hide the original failure
            log.debug("llm.stream_close_failed", reason=type(exc).__name__)


async def reconnect[T](
    connect: Callable[[], Awaitable[T]],
    name: str,
    delays: Sequence[float] = RECONNECT_DELAYS_S,
    sleep: Callable[[float], Awaitable[None]] = asyncio.sleep,
) -> T:
    """Try `connect`, then once after each delay; re-raises the last error when every attempt failed."""
    last: Exception | None = None
    for attempt, delay in enumerate((0.0, *delays)):
        if delay:
            await sleep(delay)
        try:
            return await connect()
        except Exception as exc:
            last = exc
            log.warning(
                "media.reconnect_failed", provider=name, attempt=attempt + 1, reason=type(exc).__name__
            )
    assert last is not None
    raise last


class TtsHealth:
    """Tracks TTS outages: after `captions_after_s` down, replies go out as captions only (and the buyer is
    told)."""

    def __init__(self, captions_after_s: float = 5.0, clock: Clock = time.monotonic) -> None:
        self._after_s = captions_after_s
        self._clock = clock
        self._down_since: float | None = None
        self._notified = False

    def down(self) -> None:
        if self._down_since is None:
            self._down_since = self._clock()

    def up(self) -> None:
        self._down_since = None
        self._notified = False

    @property
    def captions_only(self) -> bool:
        return self._down_since is not None and self._clock() - self._down_since > self._after_s

    def should_notify(self) -> bool:
        """True once per outage, when captions-only starts."""
        if self.captions_only and not self._notified:
            self._notified = True
            return True
        return False


async def recover_browser(
    relaunch: Callable[[], Awaitable[None]],
    restore_state: Callable[[], Awaitable[bool]],
    open_url: Callable[[str], Awaitable[None]],
    relogin: Callable[[], Awaitable[None]],
    say: Callable[[str], Awaitable[None]],
    last_url: str,
) -> None:
    """Browser crash: tell the buyer, relaunch the context, restore the login (or log in again), reopen the
    page."""
    await say(RELOAD_LINE)
    await relaunch()
    if not await restore_state():
        await relogin()
    await open_url(last_url)


async def with_relogin[T](
    action: Callable[[], Awaitable[T]],
    login_expired: Callable[[], Awaitable[bool]],
    relogin: Callable[[], Awaitable[None]],
) -> T:
    """Run the action; when it left the agent on a login page, log in silently and retry it once."""
    result = await action()
    if not await login_expired():
        return result
    log.info("login.expired_mid_session")
    await relogin()
    return await action()


class IdleAction(StrEnum):
    NONE = "none"
    PROMPT = "prompt"
    END = "end"


class IdleTracker:
    """Buyer silence: one gentle prompt at `prompt_after_s`, end at `end_after_s` (AssignSession limits)."""

    def __init__(
        self, prompt_after_s: float = 60.0, end_after_s: float = 180.0, clock: Clock = time.monotonic
    ) -> None:
        self._prompt_after_s = prompt_after_s
        self._end_after_s = end_after_s
        self._clock = clock
        self._last = clock()
        self._prompted = False

    def activity(self) -> None:
        self._last = self._clock()
        self._prompted = False

    def check(self) -> IdleAction:
        silent = self._clock() - self._last
        if silent >= self._end_after_s:
            return IdleAction.END
        if silent >= self._prompt_after_s and not self._prompted:
            self._prompted = True
            return IdleAction.PROMPT
        return IdleAction.NONE


class AbuseAction(StrEnum):
    NONE = "none"
    WARN = "warn"
    END = "end"


class AbuseTracker:
    """Abuse (classifier) or 3 off-topic attempts: the first time a warning, the next time end the session."""

    def __init__(self, off_topic_limit: int = 3) -> None:
        self._off_topic_limit = off_topic_limit
        self._off_topic = 0
        self._warned = False

    def _strike(self) -> AbuseAction:
        if self._warned:
            return AbuseAction.END
        self._warned = True
        return AbuseAction.WARN

    def abusive(self) -> AbuseAction:
        return self._strike()

    def off_topic(self) -> AbuseAction:
        self._off_topic += 1
        if self._off_topic < self._off_topic_limit:
            return AbuseAction.NONE
        self._off_topic = 0
        return self._strike()
