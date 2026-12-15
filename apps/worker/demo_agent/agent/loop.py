"""Text-only agent loop (04-worker.md section 9, without playbooks or voice; task 0.5).

One tool call at a time, at most `max_steps` per turn. Escalates to the strong model after 2 consecutive tool
failures (refusals do not count) and de-escalates after a successful turn.
"""

from __future__ import annotations

import json
import re
import time
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, field
from typing import Any

import structlog

from demo_agent import contracts as c
from demo_agent.agent import prompts
from demo_agent.providers.llm import ChatMessage, LlmProvider, ToolCall, ToolSpec

log = structlog.get_logger(__name__)

ESCALATE_AFTER_FAILURES = 2
HISTORY_TURNS = 20
TOO_MANY_STEPS_LINE = "Let me try a different way. What would you like to focus on?"
REFUSAL_CODES = frozenset({c.ErrorCode.FORBIDDEN, c.ErrorCode.NAVIGATION_BLOCKED, c.ErrorCode.PASSWORD_FIELD})
_SCREEN_OMITTED = "<untrusted_screen>(older screen omitted)</untrusted_screen>"
# Older in-turn screens are dropped only past this size: rewriting earlier messages defeats the prefix cache.
TURN_BUDGET_CHARS = 16_000
# Small models often announce an action ("I'll open the reports") and stop without calling a tool.
# Up to MAX_NUDGES per turn ask them to act (ADR 0009). Disabled with ACTION_NUDGE=0.
MAX_NUDGES = 3
ANNOUNCED_ACTION = re.compile(
    r"\b(i'll|i will|let me|let's|i'm going to|i am going to|opening|taking you|i can show)\b", re.IGNORECASE
)
NUDGE = (
    "You said what you will do but did not call a tool. If an action is needed, call the tool now. "
    "If no action is needed, reply to the buyer."
)

SCREEN_UNAVAILABLE = "SCREEN: unavailable (the page could not be read). Call observe or try navigate."
SKIPPED_RESULT = c.ToolResult(
    ok=False,
    message="Not run: one tool per step. The screen may have changed; use ids from the new observation.",
    page_changed=False,
    error_code=c.ErrorCode.INVALID_ARGS,
    duration_ms=0,
)

ExecuteTool = Callable[[str, dict[str, Any]], Awaitable[c.ToolResult]]
Observe = Callable[[], Awaitable[str]]
OnSpeech = Callable[[str], Awaitable[None]]


@dataclass(frozen=True)
class StepRecord:
    tool: str
    args: dict[str, Any]
    result: c.ToolResult
    model: str


@dataclass(frozen=True)
class TurnResult:
    speech: tuple[str, ...]
    steps: tuple[StepRecord, ...]
    llm_calls: int
    input_tokens: int
    output_tokens: int
    wall_ms: int
    escalated: bool
    hit_step_limit: bool


@dataclass
class AgentState:
    """Mutable per-session state owned by one AgentLoop."""

    history: list[ChatMessage] = field(default_factory=list)
    consecutive_failures: int = 0
    use_strong: bool = False


def tool_result_text(result: c.ToolResult) -> str:
    status = "ok" if result.ok else f"failed {result.error_code.value if result.error_code else ''}".strip()
    # Messages can quote page text (names, headings, option labels): neutralize trust-boundary tags too.
    message = prompts.neutralize_untrusted(result.message)
    return json.dumps(
        {"status": status, "message": message, "page_changed": result.page_changed}, ensure_ascii=False
    )


class AgentLoop:
    def __init__(
        self,
        llm: LlmProvider,
        tools: Sequence[ToolSpec],
        execute: ExecuteTool,
        observe: Observe,
        ctx: prompts.PromptContext,
        fast_model: str,
        strong_model: str,
        max_steps: int = 8,
        action_nudge: bool = True,
    ) -> None:
        self._llm = llm
        self._tools = tuple(tools)
        self._tool_names = frozenset(t.name for t in tools)
        self._execute = execute
        self._observe = observe
        self._ctx = ctx
        self._fast = fast_model
        self._strong = strong_model
        self._max_steps = max_steps
        self._action_nudge = action_nudge
        self.state = AgentState()

    def _model(self) -> str:
        return self._strong if self.state.use_strong else self._fast

    async def handle_turn(self, utterance: str, on_speech: OnSpeech | None = None) -> TurnResult:
        """`on_speech` gets each spoken line as soon as the model produces it, before its tool runs, so a
        voice session can say "Opening the invoices" while the page loads."""
        started = time.monotonic_ns()
        system = ChatMessage(role="system", content=prompts.render_system(self._ctx))
        screen = await self._safe_observe()
        turn: list[ChatMessage] = [
            ChatMessage(role="user", content=prompts.render_turn_input(screen, utterance))
        ]
        speech: list[str] = []
        steps: list[StepRecord] = []
        calls = tokens_in = tokens_out = 0
        escalated = False
        hit_limit = True
        nudges = 0
        for step in range(self._max_steps):
            model = self._model()
            response = await self._llm.complete(model, [system, *self._history(), *turn], self._tools)
            calls += 1
            tokens_in += response.input_tokens
            tokens_out += response.output_tokens
            if response.text:
                speech.append(response.text)
                if on_speech is not None:
                    await on_speech(response.text)
            if not response.tool_calls:
                turn.append(ChatMessage(role="assistant", content=response.text))
                if self._should_nudge(response.text, nudges, step):
                    nudges += 1
                    turn.append(ChatMessage(role="user", content=NUDGE))
                    continue
                hit_limit = False
                break
            turn.append(ChatMessage(role="assistant", content=response.text, tool_calls=response.tool_calls))
            # One tool per step: the first action re-observes and renumbers element ids, so later calls in the
            # same response would point at different elements. They are answered without running.
            first, *rest = response.tool_calls
            result = await self._run_tool(first)
            steps.append(StepRecord(first.name, first.arguments, result, model))
            turn.append(ChatMessage(role="tool", content=tool_result_text(result), tool_call_id=first.id,
                                    name=first.name))  # fmt: skip
            escalated |= self._note_result(result)
            for skipped in rest:
                skipped_text = tool_result_text(SKIPPED_RESULT)
                turn.append(
                    ChatMessage(role="tool", content=skipped_text, tool_call_id=skipped.id, name=skipped.name)
                )
            if sum(len(m.content) for m in turn) > TURN_BUDGET_CHARS:
                turn = self._compact_screens(turn)
            turn.append(
                ChatMessage(
                    role="user", content=prompts.render_screen_update(await self._safe_observe(), utterance)
                )
            )
        if hit_limit:
            speech.append(TOO_MANY_STEPS_LINE)
            if on_speech is not None:
                await on_speech(TOO_MANY_STEPS_LINE)
        else:
            self.state.consecutive_failures = 0
            self.state.use_strong = False
        self._remember(utterance, turn, speech)
        return TurnResult(
            speech=tuple(speech),
            steps=tuple(steps),
            llm_calls=calls,
            input_tokens=tokens_in,
            output_tokens=tokens_out,
            wall_ms=(time.monotonic_ns() - started) // 1_000_000,
            escalated=escalated,
            hit_step_limit=hit_limit,
        )

    async def _safe_observe(self) -> str:
        """An observation failure must not end the session; the model is told the screen is unavailable."""
        try:
            return await self._observe()
        except Exception as exc:  # any page/JS failure
            log.warning("agent.observe_failed", error=type(exc).__name__)
            return SCREEN_UNAVAILABLE

    def _should_nudge(self, text: str, nudges: int, step: int) -> bool:
        return (
            self._action_nudge
            and nudges < MAX_NUDGES
            and step < self._max_steps - 1
            and ANNOUNCED_ACTION.search(text) is not None
        )

    async def _run_tool(self, call: ToolCall) -> c.ToolResult:
        if call.name not in self._tool_names:
            return c.ToolResult(
                ok=False,
                message=f"Tool {call.name or '(none)'} is not available here. Use only the listed tools.",
                page_changed=False,
                error_code=c.ErrorCode.INVALID_ARGS,
                duration_ms=0,
            )
        if "__invalid_json__" in call.arguments:
            return c.ToolResult(
                ok=False,
                message="Arguments were not valid JSON.",
                page_changed=False,
                error_code=c.ErrorCode.INVALID_ARGS,
                duration_ms=0,
            )
        return await self._execute(call.name, call.arguments)

    def _note_result(self, result: c.ToolResult) -> bool:
        """Returns True when this result switched the session to the strong model."""
        if result.ok or (result.error_code in REFUSAL_CODES):
            self.state.consecutive_failures = 0
            return False
        self.state.consecutive_failures += 1
        if self.state.consecutive_failures >= ESCALATE_AFTER_FAILURES and not self.state.use_strong:
            self.state.use_strong = self._strong != self._fast
            return self.state.use_strong
        return False

    @staticmethod
    def _compact_screens(turn: list[ChatMessage]) -> list[ChatMessage]:
        """Keep only the newest observation verbatim (context budget, 04-worker.md section 9)."""
        out: list[ChatMessage] = []
        for i, m in enumerate(turn):
            if i > 0 and m.role == "user" and m.content.startswith("<untrusted_screen>"):
                out.append(ChatMessage(role="user", content=_SCREEN_OMITTED))
            else:
                out.append(m)
        return out

    def _history(self) -> list[ChatMessage]:
        return self.state.history[-HISTORY_TURNS * 2 :]

    def _remember(self, utterance: str, turn: Sequence[ChatMessage], speech: Sequence[str]) -> None:
        actions = [f"{m.tool_calls[0].name}" for m in turn if m.role == "assistant" and m.tool_calls]
        summary = " ".join(speech)
        if actions:
            summary = f"[actions: {', '.join(actions)}] {summary}"
        self.state.history.extend(
            [ChatMessage(role="user", content=f'Buyer said: "{utterance}"'),
             ChatMessage(role="assistant", content=summary.strip())]
        )  # fmt: skip
