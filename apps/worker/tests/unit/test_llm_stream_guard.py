"""Idle (inter-token) timeout and truncated-stream detection for streamed LLM replies."""

from __future__ import annotations

import asyncio
from collections.abc import AsyncIterator, Sequence
from dataclasses import dataclass

import pytest

from demo_agent.providers.llm import (
    ChatMessage,
    FakeLlmProvider,
    LlmError,
    LlmResponse,
    LlmStreamStalledError,
    LlmStreamTruncatedError,
    StreamEvent,
    TextDelta,
    ToolCall,
    ToolSpec,
    guard_stream,
    guard_text_stream,
)
from demo_agent.session.brain import FirstTokenTimeout
from demo_agent.session.recovery import LlmGuard, LlmUnavailableError

MODEL = "ollama/test"
MSGS = (ChatMessage(role="user", content="hi"),)


@dataclass
class StallingProvider(FakeLlmProvider):
    """Streams the first scripted word, then hangs (a stream that stalls mid-way)."""

    stall_s: float = 5.0

    async def stream(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> AsyncIterator[StreamEvent]:
        yield TextDelta("Hello ")
        await asyncio.sleep(self.stall_s)
        yield LlmResponse(text="Hello there", tool_calls=(), model=model)

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        yield "Hello "
        await asyncio.sleep(self.stall_s)
        yield "there"


@dataclass
class TruncatedProvider(FakeLlmProvider):
    """Streams text deltas but ends without the final LlmResponse."""

    async def stream(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> AsyncIterator[StreamEvent]:
        yield TextDelta("Hello ")


async def _collect(events: AsyncIterator[object]) -> list[object]:
    return [e async for e in events]


async def test_normal_stream_is_unchanged() -> None:
    fake = FakeLlmProvider([LlmResponse(text="Hello there friend", tool_calls=(), model=MODEL)])
    events = await _collect(FirstTokenTimeout(fake, idle_timeout_s=1.0).stream(MODEL, MSGS))
    assert [e.text for e in events if isinstance(e, TextDelta)] == ["Hello ", "there ", "friend"]
    assert isinstance(events[-1], LlmResponse)
    assert events[-1].text == "Hello there friend"


async def test_tool_call_only_response_is_a_proper_finish() -> None:
    call = ToolCall(id="c1", name="click", arguments={})
    fake = FakeLlmProvider([LlmResponse(text="", tool_calls=(call,), model=MODEL)])
    events = await _collect(FirstTokenTimeout(fake).stream(MODEL, MSGS))
    assert events == [LlmResponse(text="", tool_calls=(call,), model=MODEL)]


async def test_stalled_stream_raises_retryable_error_after_idle_timeout() -> None:
    llm = FirstTokenTimeout(StallingProvider([]), idle_timeout_s=0.05)
    seen: list[object] = []
    with pytest.raises(LlmStreamStalledError) as info:
        async for event in llm.stream(MODEL, MSGS):
            seen.append(event)
    assert seen == [TextDelta("Hello ")]
    assert isinstance(info.value, LlmError)
    assert info.value.retryable is True


async def test_empty_stream_is_truncated_not_success() -> None:
    fake = FakeLlmProvider([])  # empty script: final response has no text and no tool calls
    with pytest.raises(LlmStreamTruncatedError) as info:
        await _collect(FirstTokenTimeout(fake).stream(MODEL, MSGS))
    assert info.value.retryable is True


async def test_stream_without_final_response_is_truncated() -> None:
    with pytest.raises(LlmStreamTruncatedError, match="no final response"):
        await _collect(FirstTokenTimeout(TruncatedProvider([])).stream(MODEL, MSGS))


async def test_first_event_not_limited_by_idle_timeout() -> None:
    async def slow_first() -> AsyncIterator[StreamEvent]:
        await asyncio.sleep(0.1)
        yield LlmResponse(text="ok", tool_calls=(), model=MODEL)

    events = await _collect(guard_stream(slow_first(), MODEL, idle_timeout_s=0.01))
    assert len(events) == 1


async def test_text_stream_stall_raises_after_first_delta() -> None:
    deltas = StallingProvider([]).stream_text(MODEL, MSGS)
    seen: list[str] = []
    with pytest.raises(LlmStreamStalledError):
        async for d in guard_text_stream(deltas, MODEL, idle_timeout_s=0.05):
            seen.append(d)
    assert seen == ["Hello "]


async def test_text_stream_normal_unchanged() -> None:
    fake = FakeLlmProvider([LlmResponse(text="Hi there", tool_calls=(), model=MODEL)])
    deltas = await _collect(guard_text_stream(fake.stream_text(MODEL, MSGS), MODEL, idle_timeout_s=1.0))
    assert deltas == ["Hi ", "there"]


async def test_llm_guard_fails_over_on_empty_stream() -> None:
    fake = FakeLlmProvider([LlmResponse(text="", tool_calls=(), model=MODEL)])
    guard = LlmGuard(fake, fallbacks=("ollama/other",))
    # the empty primary is treated as a failure, the fallback's (empty script) too: no model answered
    with pytest.raises(LlmUnavailableError):
        await _collect(guard.stream(MODEL, MSGS))
    assert len(fake.requests) == 2
