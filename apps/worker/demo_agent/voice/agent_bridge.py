"""LiveKit `llm.LLM` adapter that runs one browser-agent turn per buyer utterance (task 0.10).

The voice session sees an LLM that streams the agent's spoken lines; behind it `AgentLoop.handle_turn` calls
the typed tools (hard rules 1 and 2 hold: tools go through the executor as in text mode). Lines are streamed
as the model produces them, so "Opening the invoices" is spoken while the page loads.

Turns never overlap: a barge-in cancels the speech stream, not the browser action in progress. That turn runs
to the end (its remaining lines are dropped) and the next turn starts after it, on the screen it left.
"""

from __future__ import annotations

import asyncio
from collections.abc import Callable
from typing import Any, Literal

import structlog
from livekit.agents import APIConnectOptions, llm
from livekit.agents.llm import ChatChunk, ChoiceDelta
from livekit.agents.types import DEFAULT_API_CONNECT_OPTIONS, NOT_GIVEN, NotGivenOr
from livekit.agents.utils import shortuuid

from demo_agent.agent.loop import AgentLoop, TurnResult

log = structlog.get_logger(__name__)

ExtraEvents = Literal["metrics_collected", "error"]
# 04-worker section 14: when a turn fails, apologise and ask the buyer to repeat.
APOLOGY_LINE = "Sorry, something went wrong on my side. Could you say that again?"


def last_user_text(chat_ctx: llm.ChatContext) -> str:
    for item in reversed(chat_ctx.items):
        if getattr(item, "type", None) == "message" and getattr(item, "role", None) == "user":
            return str(getattr(item, "text_content", "") or "").strip()
    return ""


class AgentLoopLLM(llm.LLM[ExtraEvents]):
    def __init__(
        self, loop: AgentLoop, model: str, on_turn: Callable[[str, TurnResult], None] | None = None
    ) -> None:
        super().__init__()
        self._loop = loop
        self._model = model
        self._on_turn = on_turn
        self._lock = asyncio.Lock()
        self._turns: set[asyncio.Task[None]] = set()

    @property
    def model(self) -> str:
        return self._model

    @property
    def provider(self) -> str:
        return "agent-loop"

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
        return _LoopStream(self, chat_ctx=chat_ctx, conn_options=conn_options)

    def start_turn(self, utterance: str, lines: asyncio.Queue[str | None]) -> asyncio.Task[None]:
        """Runs the turn in its own task (cancelling the speech stream must not cancel a browser action)."""

        async def speak(text: str) -> None:
            lines.put_nowait(text)

        async def run() -> None:
            try:
                async with self._lock:
                    result = await self._loop.handle_turn(utterance, on_speech=speak)
            except Exception as exc:
                log.warning("agent_turn.failed", error=type(exc).__name__)
                lines.put_nowait(APOLOGY_LINE)
                return
            finally:
                lines.put_nowait(None)
            if self._on_turn is not None:
                try:
                    self._on_turn(utterance, result)
                except Exception as exc:  # reporting must not affect the conversation
                    log.warning("agent_turn.report_failed", error=type(exc).__name__)

        task = asyncio.ensure_future(run())
        self._turns.add(task)
        task.add_done_callback(self._turns.discard)
        return task

    async def idle(self) -> None:
        """Waits until no turn is running (for shutdown and tests)."""
        while self._turns:
            await asyncio.gather(*self._turns, return_exceptions=True)

    async def cancel(self) -> None:
        """Stops running turns (session teardown: a turn may sit in a long LLM or browser call)."""
        turns = list(self._turns)
        for task in turns:
            task.cancel()
        await asyncio.gather(*turns, return_exceptions=True)

    async def aclose(self) -> None:
        await self.idle()
        await super().aclose()


class _LoopStream(llm.LLMStream):
    def __init__(
        self, bridge: AgentLoopLLM, *, chat_ctx: llm.ChatContext, conn_options: APIConnectOptions
    ) -> None:
        super().__init__(bridge, chat_ctx=chat_ctx, tools=[], conn_options=conn_options)
        self._bridge = bridge

    async def _run(self) -> None:
        utterance = last_user_text(self._chat_ctx)
        if not utterance:
            return
        request_id = shortuuid()
        lines: asyncio.Queue[str | None] = asyncio.Queue()
        self._bridge.start_turn(utterance, lines)
        while (text := await lines.get()) is not None:
            # Trailing space: lines are separate sentences for the TTS sentence splitter.
            self._event_ch.send_nowait(
                ChatChunk(id=request_id, delta=ChoiceDelta(role="assistant", content=f"{text.strip()} "))
            )
