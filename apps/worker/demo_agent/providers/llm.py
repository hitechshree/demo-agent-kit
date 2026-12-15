"""LLM provider interface and adapters (CLAUDE.md section 4: no vendor SDK calls outside adapters).

Model ids look like `<provider>/<model>`, e.g. `ollama/qwen3:4b` or `openai/gpt-4.1-mini`.

- `OllamaProvider`: native `/api/chat` (keyless, local).
- `OpenAICompatProvider`: `/v1/chat/completions`. Talks to OpenAI when `OPENAI_API_KEY` is set, and to
  Ollama's OpenAI-compatible endpoint (`openai-compat/<model>`) without any key.
- `FakeLlmProvider`: scripted responses for tests (hard rule 11).
"""

from __future__ import annotations

import json
import re
import time
from collections.abc import AsyncIterator, Sequence
from dataclasses import dataclass, field
from typing import Any, Literal, Protocol

import httpx
import structlog

log = structlog.get_logger(__name__)

DEFAULT_TIMEOUT_S = 600.0  # CPU-only local models can take minutes on long prompts
Role = Literal["system", "user", "assistant", "tool"]
# Spoken replies are at most 3 short sentences plus one tool call; the cap also stops runaway repetition.
MAX_OUTPUT_TOKENS = 400
DEFAULT_NUM_CTX = 8192


class LlmError(RuntimeError):
    """Provider failure. Messages never contain keys or prompt contents."""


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
    # Server-side time to the first output token, when the provider reports it (Ollama: model load + prompt
    # evaluation). None when unknown, e.g. a non-streamed call to an OpenAI-compatible API.
    first_token_ms: int | None = None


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


def _ollama_first_token_ms(data: dict[str, Any]) -> int | None:
    """Model load + prompt evaluation (nanoseconds in Ollama's reply) = time until the first output token."""
    parts = [data.get("load_duration"), data.get("prompt_eval_duration")]
    if not any(isinstance(p, int | float) for p in parts):
        return None
    return int(sum(p for p in parts if isinstance(p, int | float)) // 1_000_000)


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
            first_token_ms=_ollama_first_token_ms(data),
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
    def __init__(self, base_url: str, api_key: str = "", client: httpx.AsyncClient | None = None) -> None:
        self._base = base_url.rstrip("/")
        self._headers = {"Authorization": f"Bearer {api_key}"} if api_key else {}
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
        }
        if tools:
            body["tools"] = _openai_tools(tools)
        started = time.monotonic_ns()
        try:
            resp = await self._client.post(f"{self._base}/chat/completions", json=body, headers=self._headers)
            resp.raise_for_status()
        except httpx.HTTPError as exc:
            raise LlmError(f"chat completion failed: {type(exc).__name__}") from None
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

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        _, name = split_model_id(model)
        body: dict[str, Any] = {
            "model": name,
            "messages": [_openai_message(m, json_args=True) for m in messages],
            "temperature": 0.2,
            "max_tokens": MAX_OUTPUT_TOKENS,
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
            raise LlmError(f"chat completion stream failed: {type(exc).__name__}") from None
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

    async def stream_text(self, model: str, messages: Sequence[ChatMessage]) -> AsyncIterator[str]:
        prefix, _ = split_model_id(model)
        provider = self._providers.get(prefix)
        if provider is None:
            raise LlmError(f"no provider configured for {prefix!r} (missing key or unknown prefix)")
        async for text in provider.stream_text(model, messages):
            yield text


def build_provider(ollama_base_url: str, openai_api_key: str = "") -> RoutingProvider:
    """Keyless by default; vendor adapters are registered only when their key is present (constraint C2)."""
    providers: dict[str, LlmProvider] = {
        "ollama": OllamaProvider(ollama_base_url),
        "openai-compat": OpenAICompatProvider(f"{ollama_base_url.rstrip('/')}/v1"),
    }
    if openai_api_key:
        providers["openai"] = OpenAICompatProvider("https://api.openai.com/v1", api_key=openai_api_key)
    return RoutingProvider(providers)
