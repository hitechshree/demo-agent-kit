"""LLM provider interface and adapters (CLAUDE.md section 4: no vendor SDK calls outside adapters).

Model ids look like `<provider>/<model>`, e.g. `ollama/qwen3:4b` or `openai/gpt-4.1-mini`.

- `OllamaProvider`: native `/api/chat` (keyless, local).
- `OpenAICompatProvider`: `/chat/completions` of any OpenAI-compatible base URL. Registered as
  `openai/<model>` (OpenAI, needs `OPENAI_API_KEY`), `openai-compat/<model>` (Ollama's `/v1`, keyless),
  `sarvam/<model>` (Sarvam AI v2, needs `SARVAM_API_KEY`, ADR 0036) and `compat/<model>` (any other
  OpenAI-compatible endpoint such as Groq, OpenRouter or Gemini's OpenAI endpoint: `LLM_OPENAI_BASE_URL` +
  `LLM_OPENAI_API_KEY`, ADR 0036).
- `FakeLlmProvider`: scripted responses for tests (hard rule 11).
"""

from __future__ import annotations

import asyncio
import contextlib
import json
import re
import time
from collections.abc import AsyncIterator, Sequence
from dataclasses import dataclass, field
from typing import Any, Literal, Protocol

import httpx
import structlog
from pydantic import SecretStr

log = structlog.get_logger(__name__)

DEFAULT_TIMEOUT_S = 600.0  # CPU-only local models can take minutes on long prompts
# Longest gap between two streamed events once the stream has started (LLM_STREAM_IDLE_TIMEOUT_S). The first
# event has its own budget (FirstTokenTimeout / LlmGuard); without this a stalled stream hangs up to 600 s.
DEFAULT_STREAM_IDLE_TIMEOUT_S = 15.0
Role = Literal["system", "user", "assistant", "tool"]
# Spoken replies are at most 3 short sentences plus one tool call; the cap also stops runaway repetition.
MAX_OUTPUT_TOKENS = 400
DEFAULT_NUM_CTX = 8192


class LlmError(RuntimeError):
    """Provider failure. Messages never contain keys or prompt contents.

    `retryable` says whether the same request may succeed later (timeouts, 429, 5xx). `status` is the HTTP
    status when there was one.
    """

    def __init__(self, message: str, *, retryable: bool = True, status: int | None = None) -> None:
        super().__init__(message)
        self.retryable = retryable
        self.status = status


class LlmQuotaError(LlmError):
    """HTTP 402: the provider account has no credits left. Retrying cannot help; a human must top it up."""

    def __init__(self, provider: str) -> None:
        super().__init__(
            f"{provider}: payment required (HTTP 402), account credits are exhausted; top up the account",
            retryable=False,
            status=402,
        )


class LlmStreamStalledError(LlmError):
    """No streamed event arrived within the idle timeout after the stream started. Retryable."""

    def __init__(self, model: str, idle_timeout_s: float) -> None:
        super().__init__(f"{model}: stream stalled for {idle_timeout_s:g}s", retryable=True)


class LlmStreamTruncatedError(LlmError):
    """The stream ended without a proper finish (no final response, or no text and no tool call).

    Retryable.
    """

    def __init__(self, model: str, reason: str) -> None:
        super().__init__(f"{model}: stream truncated ({reason})", retryable=True)


RETRYABLE_STATUS = frozenset({408, 409, 425, 429})


def http_error(provider: str, what: str, exc: Exception) -> LlmError:
    """Maps a transport or HTTP failure to LlmError: 402 is a quota error, 429/5xx/timeouts are retryable,
    other 4xx (bad request, bad key) are not. Never includes the response body (it may echo the prompt)."""
    if isinstance(exc, httpx.HTTPStatusError):
        status = exc.response.status_code
        if status == 402:
            return LlmQuotaError(provider)
        retryable = status >= 500 or status in RETRYABLE_STATUS
        return LlmError(f"{provider} {what} failed: HTTP {status}", retryable=retryable, status=status)
    return LlmError(f"{provider} {what} failed: {type(exc).__name__}", retryable=True)


@dataclass(frozen=True)
class ToolSpec:
    name: str
    description: str
    parameters: dict[str, Any]


@dataclass(frozen=True)
class ToolCall:
    id: str
    name: str
    arguments: dict[str, Any]


@dataclass(frozen=True)
class ChatMessage:
    role: Role
    content: str
    tool_calls: tuple[ToolCall, ...] = ()
    tool_call_id: str | None = None
    name: str | None = None


@dataclass(frozen=True)
class LlmResponse:
    text: str
    tool_calls: tuple[ToolCall, ...]
    model: str
    input_tokens: int = 0
    output_tokens: int = 0
    latency_ms: int = 0
    # Server-side model load + prompt evaluation (prefill), when the provider reports it (Ollama). It is NOT
    # the time to the first spoken token: it leaves out queueing, HTTP and decoding. None when unknown.
    prefill_ms: int | None = None


@dataclass(frozen=True)
class TextDelta:
    """Part of the spoken reply, streamed before the response is complete."""

    text: str


StreamEvent = TextDelta | LlmResponse
"""`stream` yields TextDelta events, then exactly one final LlmResponse (full text and tool calls)."""


class LlmProvider(Protocol):
    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse: ...

    def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        """Spoken reply as text deltas, no tools (voice path: speech starts on the first sentence)."""
        ...


class ThinkFilter:
    """Streaming `_strip_thinking`: drops `<think>...</think>` even when split across deltas."""

    _OPEN, _CLOSE = "<think>", "</think>"

    def __init__(self) -> None:
        self._buf = ""
        self._inside = False

    def feed(self, delta: str) -> str:
        self._buf += delta
        out: list[str] = []
        while self._buf:
            tag = self._CLOSE if self._inside else self._OPEN
            idx = self._buf.lower().find(tag)
            if idx >= 0:
                if not self._inside:
                    out.append(self._buf[:idx])
                self._buf = self._buf[idx + len(tag) :]
                self._inside = not self._inside
                continue
            keep = _partial_tag_suffix(self._buf, tag)  # a tag may be split across deltas
            if not self._inside:
                out.append(self._buf[: len(self._buf) - keep])
            self._buf = self._buf[len(self._buf) - keep :]
            break
        return "".join(out)

    def flush(self) -> str:
        rest, self._buf = ("" if self._inside else self._buf), ""
        return rest


def _partial_tag_suffix(text: str, tag: str) -> int:
    lower = text.lower()
    for n in range(min(len(tag) - 1, len(text)), 0, -1):
        if tag.startswith(lower[-n:]):
            return n
    return 0


def split_model_id(model_id: str) -> tuple[str, str]:
    provider, sep, name = model_id.partition("/")
    if not sep or not name:
        raise LlmError(f"model id must look like provider/model, got {model_id!r}")
    return provider, name


def _parse_arguments(raw: Any) -> dict[str, Any]:
    if isinstance(raw, dict):
        return raw
    if isinstance(raw, str) and raw.strip():
        try:
            parsed = json.loads(raw)
        except json.JSONDecodeError:
            return {"__invalid_json__": raw[:200]}
        return parsed if isinstance(parsed, dict) else {"__invalid_json__": raw[:200]}
    return {}


_THINK_BLOCK = re.compile(r"<think>.*?</think>", re.DOTALL | re.IGNORECASE)
_THINK_OPEN = re.compile(r"<think>.*", re.DOTALL | re.IGNORECASE)


def _strip_thinking(text: str) -> str:
    """Qwen3-style models may emit <think>...</think>; the buyer must never hear it (unclosed blocks too)."""
    text = _THINK_OPEN.sub("", _THINK_BLOCK.sub("", text))
    return text.replace("</think>", "").strip()


def _function(call: Any) -> dict[str, Any]:
    fn = call.get("function") if isinstance(call, dict) else None
    return fn if isinstance(fn, dict) else {}


def _openai_tools(tools: Sequence[ToolSpec]) -> list[dict[str, Any]]:
    return [
        {
            "type": "function",
            "function": {"name": t.name, "description": t.description, "parameters": t.parameters},
        }
        for t in tools
    ]


def _openai_message(m: ChatMessage, *, json_args: bool) -> dict[str, Any]:
    out: dict[str, Any] = {"role": m.role, "content": m.content}
    if m.tool_calls:
        out["tool_calls"] = [
            {
                "id": c.id,
                "type": "function",
                "function": {
                    "name": c.name,
                    "arguments": json.dumps(c.arguments) if json_args else c.arguments,
                },
            }
            for c in m.tool_calls
        ]
    if m.role == "tool":
        out["tool_call_id"] = m.tool_call_id
        if m.name:
            out["tool_name" if not json_args else "name"] = m.name
    return out


def _ollama_prefill_ms(data: dict[str, Any]) -> int | None:
    """Model load + prompt evaluation, from the nanosecond durations in Ollama's reply."""
    parts = [
        p
        for p in (data.get("load_duration"), data.get("prompt_eval_duration"))
        if isinstance(p, int | float) and not isinstance(p, bool)
    ]
    return int(sum(parts) // 1_000_000) if parts else None


class StreamingLlmProvider(LlmProvider, Protocol):
    def stream(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> AsyncIterator[StreamEvent]:
        """Text deltas as they arrive (speech starts before tools run, 04-worker.md section 9), then the
        final response with any tool calls."""
        ...


async def stream_events(
    llm: LlmProvider, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
) -> AsyncIterator[StreamEvent]:
    """`llm.stream` when the provider streams with tools; otherwise one `complete` call as a single delta."""
    stream = getattr(llm, "stream", None)
    if stream is not None:
        async for event in stream(model, messages, tools):
            yield event
        return
    response = await llm.complete(model, messages, tools)
    if response.text:
        yield TextDelta(response.text)
    yield response


async def _next_within(events: AsyncIterator[Any], timeout_s: float | None, model: str) -> Any:
    """Next item of `events`, or LlmStreamStalledError when none arrives within `timeout_s` (None: no limit;
    the first event has its own budget, applied by the caller)."""
    if timeout_s is None:
        return await anext(events)
    try:
        return await asyncio.wait_for(anext(events), timeout_s)
    except TimeoutError:
        log.warning("llm.stream_stalled", model=model, idle_timeout_s=timeout_s)
        with contextlib.suppress(Exception):
            await events.aclose()  # type: ignore[attr-defined]
        raise LlmStreamStalledError(model, timeout_s) from None


async def guard_stream(
    events: AsyncIterator[StreamEvent], model: str, idle_timeout_s: float = DEFAULT_STREAM_IDLE_TIMEOUT_S
) -> AsyncIterator[StreamEvent]:
    """Re-yields `events` with an idle timeout between events and a finish check.

    Raises LlmStreamStalledError when the gap between two events exceeds `idle_timeout_s`, and
    LlmStreamTruncatedError when the stream ends without its final LlmResponse or that response has neither
    text nor tool calls (an empty or cut-off stream must not count as a successful turn). The first event is
    not limited here: callers apply their first-token budget.
    """
    events = events.__aiter__()
    final: LlmResponse | None = None
    started = False
    while True:
        try:
            event = await _next_within(events, idle_timeout_s if started else None, model)
        except StopAsyncIteration:
            break
        started = True
        if isinstance(event, LlmResponse):
            final = event
        yield event
    if final is None:
        raise LlmStreamTruncatedError(model, "no final response")
    if not final.text.strip() and not final.tool_calls:
        raise LlmStreamTruncatedError(model, "empty response")


async def guard_text_stream(
    deltas: AsyncIterator[str], model: str, idle_timeout_s: float = DEFAULT_STREAM_IDLE_TIMEOUT_S
) -> AsyncIterator[str]:
    """`guard_stream` for `stream_text`: idle timeout between deltas; a stream with no text is truncated."""
    deltas = deltas.__aiter__()
    spoke = started = False
    while True:
        try:
            delta = await _next_within(deltas, idle_timeout_s if started else None, model)
        except StopAsyncIteration:
            break
        started = True
        spoke = spoke or bool(delta.strip())
        yield delta
    if not spoke:
        raise LlmStreamTruncatedError(model, "empty response")


class OllamaProvider:
    def __init__(
        self,
        base_url: str,
        client: httpx.AsyncClient | None = None,
        think: bool = False,
        num_ctx: int = DEFAULT_NUM_CTX,
    ) -> None:
        self._base = base_url.rstrip("/")
        self._num_ctx = num_ctx
        self._client = client or httpx.AsyncClient(timeout=DEFAULT_TIMEOUT_S)
        self._think = think

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        _, name = split_model_id(model)
        body: dict[str, Any] = {
            "model": name,
            "messages": [_openai_message(m, json_args=False) for m in messages],
            "stream": False,
            "think": self._think,
            "options": {"temperature": 0.2, "num_ctx": self._num_ctx, "num_predict": MAX_OUTPUT_TOKENS},
        }
        if tools:
            body["tools"] = _openai_tools(tools)
        started = time.monotonic_ns()
        try:
            resp = await self._client.post(f"{self._base}/api/chat", json=body)
            resp.raise_for_status()
        except httpx.HTTPError as exc:
            raise LlmError(f"ollama request failed: {type(exc).__name__}") from None
        data = resp.json()
        msg = data.get("message", {})
        calls = tuple(
            ToolCall(
                id=f"call_{i}",
                name=str(_function(c).get("name") or ""),
                arguments=_parse_arguments(_function(c).get("arguments")),
            )
            for i, c in enumerate(msg.get("tool_calls") or [])
        )
        return LlmResponse(
            text=_strip_thinking(str(msg.get("content") or "")),
            tool_calls=calls,
            model=model,
            input_tokens=int(data.get("prompt_eval_count") or 0),
            output_tokens=int(data.get("eval_count") or 0),
            latency_ms=(time.monotonic_ns() - started) // 1_000_000,
            prefill_ms=_ollama_prefill_ms(data),
        )

    async def stream(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> AsyncIterator[StreamEvent]:
        _, name = split_model_id(model)
        body: dict[str, Any] = {
            "model": name,
            "messages": [_openai_message(m, json_args=False) for m in messages],
            "stream": True,
            "think": self._think,
            "options": {"temperature": 0.2, "num_ctx": self._num_ctx, "num_predict": MAX_OUTPUT_TOKENS},
        }
        if tools:
            body["tools"] = _openai_tools(tools)
        think = ThinkFilter()
        text: list[str] = []
        raw_calls: list[Any] = []
        final: dict[str, Any] = {}
        started = time.monotonic_ns()
        try:
            async with self._client.stream("POST", f"{self._base}/api/chat", json=body) as resp:
                resp.raise_for_status()
                async for line in resp.aiter_lines():
                    if not line.strip():
                        continue
                    data = json.loads(line)
                    if data.get("error"):
                        raise LlmError(f"ollama stream error: {str(data['error'])[:200]}")
                    message = data.get("message") or {}
                    raw_calls.extend(message.get("tool_calls") or [])
                    if delta := think.feed(str(message.get("content") or "")):
                        text.append(delta)
                        yield TextDelta(delta)
                    if data.get("done"):
                        final = data
                        break
        except (httpx.HTTPError, json.JSONDecodeError) as exc:
            raise LlmError(f"ollama stream failed: {type(exc).__name__}") from None
        if not final:
            raise LlmStreamTruncatedError(model, "stream ended without done")
        if rest := think.flush():
            text.append(rest)
            yield TextDelta(rest)
        yield LlmResponse(
            text="".join(text).strip(),
            tool_calls=tuple(
                ToolCall(
                    id=f"call_{i}",
                    name=str(_function(c).get("name") or ""),
                    arguments=_parse_arguments(_function(c).get("arguments")),
                )
                for i, c in enumerate(raw_calls)
            ),
            model=model,
            input_tokens=int(final.get("prompt_eval_count") or 0),
            output_tokens=int(final.get("eval_count") or 0),
            latency_ms=(time.monotonic_ns() - started) // 1_000_000,
            prefill_ms=_ollama_prefill_ms(final),
        )

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        _, name = split_model_id(model)
        body: dict[str, Any] = {
            "model": name,
            "messages": [_openai_message(m, json_args=False) for m in messages],
            "stream": True,
            "think": self._think,
            "options": {"temperature": 0.2, "num_ctx": self._num_ctx, "num_predict": MAX_OUTPUT_TOKENS},
        }
        think = ThinkFilter()
        try:
            async with self._client.stream("POST", f"{self._base}/api/chat", json=body) as resp:
                resp.raise_for_status()
                async for line in resp.aiter_lines():
                    if not line.strip():
                        continue
                    data = json.loads(line)
                    if data.get("error"):
                        raise LlmError(f"ollama stream error: {str(data['error'])[:200]}")
                    if text := think.feed(str((data.get("message") or {}).get("content") or "")):
                        yield text
                    if data.get("done"):
                        break
        except (httpx.HTTPError, json.JSONDecodeError) as exc:
            raise LlmError(f"ollama stream failed: {type(exc).__name__}") from None
        if rest := think.flush():
            yield rest


class OpenAICompatProvider:
    """Any OpenAI-compatible `/chat/completions` endpoint. `headers` replaces the default bearer header for
    vendors that authenticate differently (Sarvam: `api-subscription-key`)."""

    def __init__(
        self,
        base_url: str,
        api_key: str = "",
        client: httpx.AsyncClient | None = None,
        *,
        name: str = "chat completion",
        headers: dict[str, str] | None = None,
        extra_body: dict[str, Any] | None = None,
    ) -> None:
        self._base = base_url.rstrip("/")
        if headers is not None:
            self._headers = dict(headers)
        else:
            self._headers = {"Authorization": f"Bearer {api_key}"} if api_key else {}
        self._name = name
        self._extra = dict(extra_body or {})
        self._client = client or httpx.AsyncClient(timeout=DEFAULT_TIMEOUT_S)

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        _, name = split_model_id(model)
        body: dict[str, Any] = {
            "model": name,
            "messages": [_openai_message(m, json_args=True) for m in messages],
            "temperature": 0.2,
            "max_tokens": MAX_OUTPUT_TOKENS,
            **self._extra,
        }
        if tools:
            body["tools"] = _openai_tools(tools)
        started = time.monotonic_ns()
        try:
            resp = await self._client.post(f"{self._base}/chat/completions", json=body, headers=self._headers)
            resp.raise_for_status()
        except httpx.HTTPError as exc:
            raise http_error(self._name, "request", exc) from None
        data = resp.json()
        choice = (data.get("choices") or [{}])[0].get("message", {})
        calls = tuple(
            ToolCall(
                id=str((c.get("id") if isinstance(c, dict) else None) or f"call_{i}"),
                name=str(_function(c).get("name") or ""),
                arguments=_parse_arguments(_function(c).get("arguments")),
            )
            for i, c in enumerate(choice.get("tool_calls") or [])
        )
        usage = data.get("usage") or {}
        return LlmResponse(
            text=_strip_thinking(str(choice.get("content") or "")),
            tool_calls=calls,
            model=model,
            input_tokens=int(usage.get("prompt_tokens") or 0),
            output_tokens=int(usage.get("completion_tokens") or 0),
            latency_ms=(time.monotonic_ns() - started) // 1_000_000,
        )

    async def stream(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> AsyncIterator[StreamEvent]:
        _, name = split_model_id(model)
        body: dict[str, Any] = {
            "model": name,
            "messages": [_openai_message(m, json_args=True) for m in messages],
            "temperature": 0.2,
            "max_tokens": MAX_OUTPUT_TOKENS,
            **self._extra,
            "stream": True,
            "stream_options": {"include_usage": True},
        }
        if tools:
            body["tools"] = _openai_tools(tools)
        think = ThinkFilter()
        text: list[str] = []
        calls: dict[int, dict[str, str]] = {}
        usage: dict[str, Any] = {}
        finished = False
        started = time.monotonic_ns()
        try:
            async with self._client.stream(
                "POST", f"{self._base}/chat/completions", json=body, headers=self._headers
            ) as resp:
                resp.raise_for_status()
                async for line in resp.aiter_lines():
                    payload = line.removeprefix("data:").strip()
                    if not payload or not line.startswith("data:"):
                        continue
                    if payload == "[DONE]":
                        finished = True
                        break
                    chunk = json.loads(payload)
                    usage = chunk.get("usage") or usage
                    choices = chunk.get("choices") or [{}]
                    choice = choices[0] if choices else {}
                    finished = finished or bool(choice.get("finish_reason"))
                    delta = choice.get("delta") or {}
                    for part in delta.get("tool_calls") or []:
                        slot = calls.setdefault(
                            int(part.get("index") or 0), {"id": "", "name": "", "args": ""}
                        )
                        slot["id"] = str(part.get("id") or slot["id"])
                        function = part.get("function") or {}
                        slot["name"] += str(function.get("name") or "")
                        slot["args"] += str(function.get("arguments") or "")
                    if piece := think.feed(str(delta.get("content") or "")):
                        text.append(piece)
                        yield TextDelta(piece)
        except (httpx.HTTPError, json.JSONDecodeError) as exc:
            raise http_error(self._name, "stream", exc) from None
        if not finished:
            raise LlmStreamTruncatedError(model, "no finish reason")
        if rest := think.flush():
            text.append(rest)
            yield TextDelta(rest)
        yield LlmResponse(
            text="".join(text).strip(),
            tool_calls=tuple(
                ToolCall(
                    id=slot["id"] or f"call_{i}", name=slot["name"], arguments=_parse_arguments(slot["args"])
                )
                for i, slot in sorted(calls.items())
            ),
            model=model,
            input_tokens=int(usage.get("prompt_tokens") or 0),
            output_tokens=int(usage.get("completion_tokens") or 0),
            latency_ms=(time.monotonic_ns() - started) // 1_000_000,
        )

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        _, name = split_model_id(model)
        body: dict[str, Any] = {
            "model": name,
            "messages": [_openai_message(m, json_args=True) for m in messages],
            "temperature": 0.2,
            "max_tokens": MAX_OUTPUT_TOKENS,
            **self._extra,
            "stream": True,
        }
        think = ThinkFilter()
        try:
            async with self._client.stream(
                "POST", f"{self._base}/chat/completions", json=body, headers=self._headers
            ) as resp:
                resp.raise_for_status()
                async for line in resp.aiter_lines():
                    payload = line.removeprefix("data:").strip()
                    if not payload or not line.startswith("data:"):
                        continue
                    if payload == "[DONE]":
                        break
                    choices = json.loads(payload).get("choices") or [{}]
                    delta = str((choices[0].get("delta") or {}).get("content") or "")
                    if text := think.feed(delta):
                        yield text
        except (httpx.HTTPError, json.JSONDecodeError) as exc:
            raise http_error(self._name, "stream", exc) from None
        if rest := think.flush():
            yield rest


@dataclass
class FakeLlmProvider:
    """Returns scripted responses in order and records every request."""

    script: list[LlmResponse]
    requests: list[tuple[str, tuple[ChatMessage, ...], tuple[ToolSpec, ...]]] = field(default_factory=list)

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        self.requests.append((model, tuple(messages), tuple(tools)))
        if not self.script:
            return LlmResponse(text="", tool_calls=(), model=model)
        return self.script.pop(0)

    async def stream(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> AsyncIterator[StreamEvent]:
        response = await self.complete(model, messages, tools)
        for word in re.findall(r"\S+\s*", response.text):
            yield TextDelta(word)
        yield response

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        response = await self.complete(model, messages)
        for word in re.findall(r"\S+\s*", response.text):
            yield word


class RoutingProvider:
    """Dispatches by the provider prefix of the model id."""

    def __init__(self, providers: dict[str, LlmProvider]) -> None:
        self._providers = providers

    async def complete(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> LlmResponse:
        prefix, _ = split_model_id(model)
        provider = self._providers.get(prefix)
        if provider is None:
            raise LlmError(f"no provider configured for {prefix!r} (missing key or unknown prefix)")
        return await provider.complete(model, messages, tools)

    async def stream(
        self, model: str, messages: Sequence[ChatMessage], tools: Sequence[ToolSpec] = ()
    ) -> AsyncIterator[StreamEvent]:
        prefix, _ = split_model_id(model)
        provider = self._providers.get(prefix)
        if provider is None:
            raise LlmError(f"no provider configured for {prefix!r} (missing key or unknown prefix)")
        async for event in stream_events(provider, model, messages, tools):
            yield event

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        prefix, _ = split_model_id(model)
        provider = self._providers.get(prefix)
        if provider is None:
            raise LlmError(f"no provider configured for {prefix!r} (missing key or unknown prefix)")
        async for text in provider.stream_text(model, messages):
            yield text


SARVAM_BASE_URL = "https://api.sarvam.ai"
SARVAM_CHAT_BASE_URL = f"{SARVAM_BASE_URL}/v2"
# sarvam-105b reasons by default; reasoning tokens are billed, count against max_tokens and delay the first
# spoken word. `reasoning_effort: null` turns it off (ADR 0037 from Sarvam's docs; ADR 0036).
SARVAM_CHAT_EXTRA: dict[str, Any] = {"reasoning_effort": None}


def sarvam_provider(
    api_key: str, client: httpx.AsyncClient | None = None, *, base_url: str = SARVAM_BASE_URL
) -> OpenAICompatProvider:
    """Sarvam AI chat (OpenAI-compatible v2; models `sarvam-105b`, `sarvam-105b-conversations`). ADR 0036."""
    return OpenAICompatProvider(
        f"{base_url.rstrip('/')}/v2",
        client=client,
        name="sarvam",
        headers={"api-subscription-key": api_key},
        extra_body=SARVAM_CHAT_EXTRA,
    )


def build_provider(
    ollama_base_url: str,
    openai_api_key: str = "",
    *,
    sarvam_api_key: str = "",
    sarvam_base_url: str = SARVAM_BASE_URL,
    compat_base_url: str = "",
    compat_api_key: str = "",
) -> RoutingProvider:
    """Keyless by default; vendor adapters are registered only when their key is present (constraint C2).
    `compat/<model>` is registered when `compat_base_url` is set (its key is optional)."""
    providers: dict[str, LlmProvider] = {
        "ollama": OllamaProvider(ollama_base_url),
        "openai-compat": OpenAICompatProvider(f"{ollama_base_url.rstrip('/')}/v1"),
    }
    if openai_api_key:
        providers["openai"] = OpenAICompatProvider(
            "https://api.openai.com/v1", api_key=openai_api_key, name="openai"
        )
    if sarvam_api_key:
        providers["sarvam"] = sarvam_provider(sarvam_api_key, base_url=sarvam_base_url)
    if compat_base_url:
        providers["compat"] = OpenAICompatProvider(compat_base_url, api_key=compat_api_key, name="compat")
    return RoutingProvider(providers)


class LlmSettings(Protocol):
    """The part of `WorkerSettings` that `build_provider_from_settings` reads."""

    @property
    def ollama_base_url(self) -> str: ...

    @property
    def openai_api_key(self) -> SecretStr: ...

    @property
    def sarvam_api_key(self) -> SecretStr: ...

    @property
    def sarvam_base_url(self) -> str: ...

    @property
    def llm_openai_base_url(self) -> str: ...

    @property
    def llm_openai_api_key(self) -> SecretStr: ...


def provider_credentials(settings: LlmSettings) -> dict[str, str]:
    """Keyword arguments for `build_provider` from settings (keys stay out of logs: never print this)."""
    return {
        "openai_api_key": settings.openai_api_key.get_secret_value(),
        "sarvam_api_key": settings.sarvam_api_key.get_secret_value(),
        "sarvam_base_url": settings.sarvam_base_url,
        "compat_base_url": settings.llm_openai_base_url,
        "compat_api_key": settings.llm_openai_api_key.get_secret_value(),
    }


def build_provider_from_settings(
    settings: LlmSettings, ollama_base_url: str | None = None
) -> RoutingProvider:
    return build_provider(ollama_base_url or settings.ollama_base_url, **provider_credentials(settings))
