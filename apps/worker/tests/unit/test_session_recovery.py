"""04-worker.md section 14 (errors and recovery), live-session end conditions, artefacts, context, usage."""

from __future__ import annotations

import asyncio
import json
from collections.abc import AsyncIterator, Sequence
from pathlib import Path
from typing import Any
from uuid import uuid4

import httpx
import pytest
import respx

from demo_agent.contracts.models import EndReason, EventActor, SessionEventType
from demo_agent.providers.llm import ChatMessage, FakeLlmProvider, LlmError, LlmResponse, ToolSpec
from demo_agent.providers.object_store import FakeObjectStore
from demo_agent.session.artefacts import action_log_jsonl, transcript_json, upload_artefacts
from demo_agent.session.bus import FakeBus
from demo_agent.session.context import (
    ContextError,
    InvalidRulesError,
    RuleProblem,
    SessionContext,
    fetch_context,
)
from demo_agent.session.costs import PriceTable, TokenPrice, UsageMeter
from demo_agent.session.events import EventBatcher
from demo_agent.session.live import IDLE_PROMPT_LINE, SessionSignals, watch_session
from demo_agent.session.recovery import (
    RELOAD_LINE,
    AbuseAction,
    AbuseTracker,
    CircuitBreaker,
    IdleAction,
    IdleTracker,
    LlmGuard,
    LlmUnavailableError,
    TtsHealth,
    reconnect,
    recover_browser,
    with_relogin,
)
from tests.unit.conftest import SESSION_ID, TENANT_ID, context_dict


class Clock:
    def __init__(self) -> None:
        self.now = 0.0

    def __call__(self) -> float:
        return self.now


class SlowProvider:
    """Model `slow` never answers in time; every other model answers at once."""

    def __init__(self, fail: frozenset[str] = frozenset()) -> None:
        self.calls: list[str] = []
        self._fail = fail

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        self.calls.append(model)
        if model in self._fail:
            raise LlmError("503")
        if "slow" in model:
            await asyncio.sleep(1)
        return LlmResponse(text=f"from {model}", tool_calls=(), model=model)

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        self.calls.append(model)
        if model in self._fail:
            raise LlmError("503")
        if "slow" in model:
            await asyncio.sleep(1)
        yield "Hello "
        yield model


# ----- LLM: first-token timeout, fallback, circuit breaker -----


async def test_complete_retries_once_on_the_fallback_after_a_timeout() -> None:
    provider = SlowProvider()
    guard = LlmGuard(provider, first_token_timeout_s=0.05, fallbacks=("p2/fast",))
    response = await guard.complete("p1/slow", [ChatMessage("user", "hi")])
    assert response.model == "p2/fast"
    assert provider.calls == ["p1/slow", "p2/fast"]


async def test_complete_gives_up_after_one_retry() -> None:
    provider = SlowProvider()
    guard = LlmGuard(provider, first_token_timeout_s=0.05, fallbacks=("p2/slow", "p3/fast"))
    with pytest.raises(LlmUnavailableError):
        await guard.complete("p1/slow", [ChatMessage("user", "hi")])
    assert provider.calls == ["p1/slow", "p2/slow"]


async def test_stream_falls_back_on_error_and_streams_the_rest() -> None:
    provider = SlowProvider(fail=frozenset({"p1/x"}))
    guard = LlmGuard(provider, first_token_timeout_s=0.5, fallbacks=("p2/y",))
    text = "".join([d async for d in guard.stream("p1/x", [ChatMessage("user", "hi")])])
    assert text == "Hello p2/y"


async def test_stream_timeout_on_both_raises() -> None:
    guard = LlmGuard(SlowProvider(), first_token_timeout_s=0.05, fallbacks=("p2/slow",))
    with pytest.raises(LlmUnavailableError):
        _ = [d async for d in guard.stream("p1/slow", [ChatMessage("user", "hi")])]


async def test_stream_of_an_empty_reply_ends_quietly() -> None:
    guard = LlmGuard(FakeLlmProvider([LlmResponse(text="", tool_calls=(), model="p/m")]))
    assert [d async for d in guard.stream("p/m", [ChatMessage("user", "hi")])] == []


def test_breaker_opens_after_five_failures_in_thirty_seconds_and_closes_later() -> None:
    clock = Clock()
    breaker = CircuitBreaker(clock=clock)
    for _ in range(4):
        breaker.failure("openai")
    assert not breaker.is_open("openai")
    breaker.failure("openai")
    assert breaker.is_open("openai")
    clock.now = 31
    assert not breaker.is_open("openai")


def test_breaker_forgets_failures_outside_the_window_and_on_success() -> None:
    clock = Clock()
    breaker = CircuitBreaker(clock=clock)
    for _ in range(4):
        breaker.failure("a")
    clock.now = 40
    breaker.failure("a")
    assert not breaker.is_open("a")
    for _ in range(4):
        breaker.failure("b")
    breaker.success("b")
    breaker.failure("b")
    assert not breaker.is_open("b")


async def test_open_provider_is_skipped() -> None:
    provider = SlowProvider()
    breaker = CircuitBreaker()
    for _ in range(5):
        breaker.failure("p1")
    guard = LlmGuard(provider, breaker=breaker, fallbacks=("p2/ok",))
    assert (await guard.complete("p1/ok", [])).model == "p2/ok"
    assert provider.calls == ["p2/ok"]


async def test_failures_feed_the_breaker() -> None:
    provider = SlowProvider(fail=frozenset({"p1/a"}))
    breaker = CircuitBreaker(threshold=2)
    guard = LlmGuard(provider, breaker=breaker, fallbacks=("p2/b",))
    await guard.complete("p1/a", [])
    await guard.complete("p1/a", [])
    assert breaker.is_open("p1")


# ----- STT / TTS -----


async def test_reconnect_backs_off_then_succeeds() -> None:
    sleeps: list[float] = []
    attempts = 0

    async def connect() -> str:
        nonlocal attempts
        attempts += 1
        if attempts < 3:
            raise ConnectionError
        return "ok"

    async def sleep(delay: float) -> None:
        sleeps.append(delay)

    assert await reconnect(connect, "tts", sleep=sleep) == "ok"
    assert sleeps == [0.2, 0.5]


async def test_reconnect_raises_after_all_delays() -> None:
    sleeps: list[float] = []

    async def connect() -> None:
        raise ConnectionError("down")

    async def sleep(delay: float) -> None:
        sleeps.append(delay)

    with pytest.raises(ConnectionError):
        await reconnect(connect, "stt", sleep=sleep)
    assert sleeps == [0.2, 0.5, 1.0, 2.0]


def test_tts_down_for_more_than_five_seconds_switches_to_captions_once() -> None:
    clock = Clock()
    tts = TtsHealth(clock=clock)
    tts.down()
    clock.now = 5
    assert not tts.captions_only
    clock.now = 5.5
    assert tts.captions_only and tts.should_notify() and not tts.should_notify()
    tts.up()
    assert not tts.captions_only


# ----- browser crash, login expired -----


async def test_browser_crash_reload_order_with_and_without_cached_state() -> None:
    calls: list[str] = []

    async def say(text: str) -> None:
        calls.append(f"say:{text}")

    async def relaunch() -> None:
        calls.append("relaunch")

    async def restore(ok: bool) -> bool:
        calls.append("restore")
        return ok

    async def open_url(url: str) -> None:
        calls.append(f"open:{url}")

    async def relogin() -> None:
        calls.append("relogin")

    await recover_browser(relaunch, lambda: restore(True), open_url, relogin, say, "http://a/reports")
    assert calls == [f"say:{RELOAD_LINE}", "relaunch", "restore", "open:http://a/reports"]
    calls.clear()
    await recover_browser(relaunch, lambda: restore(False), open_url, relogin, say, "http://a/x")
    assert calls == [f"say:{RELOAD_LINE}", "relaunch", "restore", "relogin", "open:http://a/x"]


async def test_expired_login_relogs_and_retries_once() -> None:
    runs: list[int] = []
    expired = [True, False]

    async def action() -> int:
        runs.append(1)
        return len(runs)

    async def login_expired() -> bool:
        return expired.pop(0)

    relogins: list[int] = []

    async def relogin() -> None:
        relogins.append(1)

    assert await with_relogin(action, login_expired, relogin) == 2
    assert len(relogins) == 1
    runs.clear()
    assert await with_relogin(action, lambda: asyncio.sleep(0, result=False), relogin) == 1


# ----- idle and abuse -----


def test_idle_prompts_once_then_ends() -> None:
    clock = Clock()
    idle = IdleTracker(clock=clock)
    clock.now = 59
    assert idle.check() is IdleAction.NONE
    clock.now = 60
    assert idle.check() is IdleAction.PROMPT
    assert idle.check() is IdleAction.NONE
    idle.activity()
    clock.now = 100
    assert idle.check() is IdleAction.NONE
    clock.now = 240
    assert idle.check() is IdleAction.END


def test_abuse_warns_once_then_ends_and_counts_off_topic() -> None:
    abuse = AbuseTracker()
    assert abuse.off_topic() is AbuseAction.NONE
    assert abuse.off_topic() is AbuseAction.NONE
    assert abuse.off_topic() is AbuseAction.WARN
    assert abuse.abusive() is AbuseAction.END


# ----- live watch -----


async def _no_prompt(text: str) -> None:
    raise AssertionError(text)


async def test_watch_ends_when_the_buyer_leaves() -> None:
    signals = SessionSignals()
    task = asyncio.create_task(watch_session(signals, 30, IdleTracker(), _no_prompt, tick_s=5))
    await asyncio.sleep(0.01)
    signals.left()
    assert await asyncio.wait_for(task, 1) is EndReason.buyer_left


async def test_watch_returns_the_first_requested_reason() -> None:
    signals = SessionSignals()
    signals.request_end(EndReason.admin_ended)
    signals.request_end(EndReason.abuse)
    assert await watch_session(signals, 30, IdleTracker(), _no_prompt) is EndReason.admin_ended


async def test_watch_ends_at_max_duration_and_idle() -> None:
    clock = Clock()
    clock.now = 0

    async def advance() -> None:
        await asyncio.sleep(0.01)
        clock.now = 30 * 60

    task = asyncio.create_task(
        watch_session(
            SessionSignals(), 30, IdleTracker(10_000, 20_000, clock=clock), _no_prompt, clock, 0.005
        )
    )
    await advance()
    assert await asyncio.wait_for(task, 1) is EndReason.max_duration

    idle_clock = Clock()
    prompts: list[str] = []

    async def prompt(text: str) -> None:
        prompts.append(text)
        idle_clock.now = 200

    tracker = IdleTracker(60, 180, idle_clock)
    idle_clock.now = 61
    reason = await asyncio.wait_for(
        watch_session(SessionSignals(), 30, tracker, prompt, idle_clock, 0.005), 2
    )
    assert reason is EndReason.idle and prompts == [IDLE_PROMPT_LINE]


# ----- artefacts -----


def _events() -> EventBatcher:
    batcher = EventBatcher(SESSION_ID, TENANT_ID, FakeBus().publish_events)
    batcher.record(
        SessionEventType.utterance_final,
        EventActor.visitor,
        {"text": "show reports", "language": "en"},
        turn_id="t_1",
    )
    batcher.record(SessionEventType.tool_call, EventActor.agent, {"tool": "navigate"}, turn_id="t_1")
    batcher.record(SessionEventType.guardrail_blocked, EventActor.system, {"rule_id": "r"}, turn_id="t_1")
    batcher.record(
        SessionEventType.utterance_final, EventActor.agent, {"text": "Here they are."}, turn_id="t_1"
    )
    return batcher


def test_transcript_and_action_log_contents() -> None:
    events = _events().events
    transcript = json.loads(transcript_json(events))
    assert [t["text"] for t in transcript["turns"]] == ["show reports", "Here they are."]
    lines = action_log_jsonl(events).decode().splitlines()
    assert [json.loads(line)["type"] for line in lines] == ["tool.call", "guardrail.blocked"]


async def test_upload_artefacts_with_recording_and_failure(tmp_path: Path) -> None:
    store = FakeObjectStore()
    video = tmp_path / "rec.webm"
    video.write_bytes(b"webm")
    refs = await upload_artefacts(store, TENANT_ID, SESSION_ID, _events().events, video)
    prefix = f"tenants/{TENANT_ID}/sessions/{SESSION_ID}/"
    assert refs.transcript_ref == prefix + "transcript.json"
    assert refs.action_log_ref == prefix + "actions.jsonl"
    assert refs.recording_ref == prefix + "recording.webm"
    failing = FakeObjectStore(fail=True)
    empty = await upload_artefacts(failing, TENANT_ID, SESSION_ID, (), tmp_path / "missing.webm")
    assert empty.transcript_ref is None and empty.recording_ref is None


# ----- session context -----


@respx.mock
async def test_fetch_context_builds_the_product_map() -> None:
    route = respx.get("http://core/internal/v1/worker/session").mock(
        return_value=httpx.Response(200, json=context_dict())
    )
    async with httpx.AsyncClient() as client:
        context = await fetch_context(client, "http://core/", "jwt")
    assert route.calls[0].request.headers["Authorization"] == "Bearer jwt"
    product_map = context.product_map()
    assert product_map.base_url == "http://fixture:4000"
    assert product_map.home_marker == "Dashboard"
    assert product_map.pages[0].key == "home"
    assert product_map.features[0].talking_points == ()
    forbidden = product_map.forbidden
    assert len(forbidden.elements) == 1 and len(forbidden.urls) == 1 and len(forbidden.requests) == 1


@respx.mock
@pytest.mark.parametrize(
    ("response", "message"),
    [
        (httpx.Response(401), "401"),
        (httpx.Response(200, content=b"{}"), "malformed"),
        (httpx.Response(200, content=b"x" * (2 * 1024 * 1024 + 1)), "too large"),
    ],
)
async def test_fetch_context_failures(response: httpx.Response, message: str) -> None:
    respx.get("http://core/internal/v1/worker/session").mock(return_value=response)
    async with httpx.AsyncClient() as client:
        with pytest.raises(ContextError, match=message) as error:
            await fetch_context(client, "http://core", "secret-jwt")
    assert "secret-jwt" not in str(error.value)


@respx.mock
async def test_fetch_context_unreachable() -> None:
    respx.get("http://core/internal/v1/worker/session").mock(side_effect=httpx.ConnectError("x"))
    async with httpx.AsyncClient() as client:
        with pytest.raises(ContextError, match="unreachable"):
            await fetch_context(client, "http://core", "jwt")


@pytest.mark.parametrize(
    ("kind", "pattern", "problem"),
    [
        ("other", {"glob": "/x"}, "unknown rule kind"),
        ("element", {}, "pattern does not fit its kind"),
        ("element", {"role": "button", "name": "Delete"}, "pattern does not fit its kind"),
        ("url", {"url_glob": "/x"}, "pattern does not fit its kind"),
        ("request", {"method": "GET"}, "pattern does not fit its kind"),
        ("element", {"role": 7}, "pattern values must be non-empty strings"),
        ("url", {"glob": ""}, "pattern values must be non-empty strings"),
        ("element", {"name_regex": "(unclosed"}, "name_regex does not compile"),
    ],
)
def test_context_refuses_rules_it_cannot_enforce(kind: str, pattern: dict[str, Any], problem: str) -> None:
    """Fail closed (ADR 0047): one unparseable rule means no product map, never a map without that rule."""
    data = context_dict()
    rule_id = str(uuid4())
    data["map"]["forbidden_rules"].append({"id": rule_id, "kind": kind, "pattern": pattern})
    with pytest.raises(InvalidRulesError) as error:
        SessionContext.model_validate(data).product_map()
    assert error.value.problems == (RuleProblem(rule_id, kind, problem),)


def test_context_keeps_every_valid_rule_kind() -> None:
    data = context_dict()
    data["map"]["forbidden_rules"] += [
        {"id": str(uuid4()), "kind": "url", "pattern": {"glob": "**/billing**"}},
        {"id": str(uuid4()), "kind": "request", "pattern": {"method": "DELETE", "url_glob": "**"}},
    ]
    forbidden = SessionContext.model_validate(data).product_map().forbidden
    assert (len(forbidden.elements), len(forbidden.urls), len(forbidden.requests)) == (1, 1, 1)


# ----- usage and cost -----


def test_usage_meter_totals_and_cost() -> None:
    meter = UsageMeter(stt_seconds=1.25, tts_chars=10)
    meter.llm("a/m", 1000, 100)
    meter.llm("a/m", 1000, -5)
    meter.llm("b/unpriced", 10, 10)
    usage = meter.usage(12.3456)
    assert usage.llm_input_tokens == 2010 and usage.llm_output_tokens == 110 and usage.duration_s == 12.346
    prices = PriceTable(version=1, llm={"a/m": TokenPrice(1.0, 2.0)})
    cost, complete = meter.cost_usd(prices)
    assert cost == pytest.approx(0.0022) and not complete
    assert UsageMeter().cost_usd(None) == (0.0, True)
    assert meter.cost_usd(None) == (0.0, False)
