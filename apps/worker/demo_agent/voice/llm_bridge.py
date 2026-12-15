"""LiveKit `llm.LLM` adapter over our `LlmProvider` (CLAUDE.md section 4: vendor calls only in our adapters).

The voice path streams the spoken reply; tools are not offered here (the browser agent loop owns tools).
"""

from __future__ import annotations

from typing import Any, Literal

from livekit.agents import APIConnectionError, APIConnectOptions, llm
from livekit.agents.llm import ChatChunk, ChoiceDelta
from livekit.agents.types import DEFAULT_API_CONNECT_OPTIONS, NOT_GIVEN, NotGivenOr
from livekit.agents.utils import shortuuid

from demo_agent.providers.llm import ChatMessage, LlmError, LlmProvider

ExtraEvents = Literal["metrics_collected", "error"]
_ROLE_MAP: dict[str, Literal["system", "user", "assistant"]] = {
    "system": "system",
    "developer": "system",
    "user": "user",
    "assistant": "assistant",
}


def to_provider_messages(chat_ctx: llm.ChatContext) -> list[ChatMessage]:
    """Text messages only; tool items and empty messages are dropped."""
    out: list[ChatMessage] = []
    for item in chat_ctx.items:
        if getattr(item, "type", None) != "message":
            continue
        role = _ROLE_MAP.get(str(getattr(item, "role", "")))
        text = getattr(item, "text_content", None)
        if role and text:
            out.append(ChatMessage(role=role, content=text))
    return out


class ProviderLLM(llm.LLM[ExtraEvents]):
    def __init__(self, provider: LlmProvider, model: str) -> None:
        super().__init__()
        self._provider = provider
        self._model = model

    @property
    def model(self) -> str:
        return self._model

    @property
    def provider(self) -> str:
        return self._model.split("/", 1)[0]

    def chat(
        self,
        *,
        chat_ctx: llm.ChatContext,
        tools: list[llm.Tool] | None = None,
        conn_options: APIConnectOptions = DEFAULT_API_CONNECT_OPTIONS,
        parallel_tool_calls: NotGivenOr[bool] = NOT_GIVEN,
        tool_choice: NotGivenOr[llm.ToolChoice] = NOT_GIVEN,
        extra_kwargs: NotGivenOr[dict[str, Any]] = NOT_GIVEN,
    ) -> llm.LLMStream:
        return _ProviderStream(self, chat_ctx=chat_ctx, tools=[], conn_options=conn_options)


class _ProviderStream(llm.LLMStream):
    def __init__(
        self,
        bridge: ProviderLLM,
        *,
        chat_ctx: llm.ChatContext,
        tools: list[llm.Tool],
        conn_options: APIConnectOptions,
    ) -> None:
        super().__init__(bridge, chat_ctx=chat_ctx, tools=tools, conn_options=conn_options)
        self._bridge = bridge

    async def _run(self) -> None:
        request_id = shortuuid()
        messages = to_provider_messages(self._chat_ctx)
        sent = False
        try:
            async for text in self._bridge._provider.stream_text(self._bridge.model, messages):
                self._event_ch.send_nowait(
                    ChatChunk(id=request_id, delta=ChoiceDelta(role="assistant", content=text))
                )
                sent = True
        except LlmError as exc:
            # LiveKit retries APIError only; a retry after partial output would repeat words.
            raise APIConnectionError(str(exc), retryable=not sent) from exc
