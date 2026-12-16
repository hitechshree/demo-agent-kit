"""Tool dispatcher: one entry point for every tool call the model makes (hard rule 1).

Order of checks: known tool -> offered in this channel -> arguments valid against the contract JSON Schema
->
rate limit (10 actions in 5 s) -> handler. Every call emits `tool.call` (arguments redacted) and
`tool.result`.
A handler bug returns INTERNAL; it never ends the session.
"""

from __future__ import annotations

import time
from collections import deque
from collections.abc import Mapping
from functools import lru_cache
from typing import Any

import structlog
from jsonschema import Draft202012Validator

from demo_agent.browser.executor import normalize_args
from demo_agent.contracts import models as c
from demo_agent.providers.llm import ToolCall
from demo_agent.telemetry.redact import redact
from demo_agent.tools import (
    book_meeting,
    click,
    end_session,
    handoff_to_human,
    highlight,
    hover,
    leave_meeting,
    navigate,
    observe,
    record_qualification,
    run_playbook,
    scroll,
    search_knowledge,
    select_option,
    send_meeting_chat,
    set_presence,
    switch_output,
    type_text,
    wait,
)
from demo_agent.tools.base import ToolContext, ToolHandler, fail
from demo_agent.tools.registry import all_tools

log = structlog.get_logger(__name__)

RATE_LIMIT_ACTIONS = 10
RATE_LIMIT_WINDOW_NS = 5_000_000_000
REDACTED_ARGS = frozenset({"text", "value"})  # typed text and qualification answers may hold personal data

HANDLERS: Mapping[str, ToolHandler] = {
    m.TOOL.name: m.TOOL
    for m in (
        navigate, click, type_text, select_option, scroll, hover, highlight, wait, observe,
        run_playbook, search_knowledge, record_qualification, book_meeting, handoff_to_human, end_session,
        send_meeting_chat, set_presence, switch_output, leave_meeting,
    )
}  # fmt: skip
# Session-bound handlers are passed per dispatcher (`extra_handlers`): meeting sessions register task 2.4's
# `PresentSlides(presenter)` there (session/meeting_runner.py, ADR 0038), because the presenter holds that
# session's slide state. Without it `present_slides` answers NOT_AVAILABLE_IN_CHANNEL ("not available yet").


@lru_cache(maxsize=64)
def _validator(tool: str) -> Draft202012Validator:
    spec, _ = all_tools()[tool]
    return Draft202012Validator(spec.parameters)


def validation_error(tool: str, args: Mapping[str, Any]) -> str | None:
    """First schema error as a short message for the model, or None when the arguments are valid."""
    error = next(iter(sorted(_validator(tool).iter_errors(dict(args)), key=lambda e: list(e.path))), None)
    if error is None:
        return None
    where = ".".join(str(p) for p in error.absolute_path) or "arguments"
    return f"Invalid {where}: {error.message[:200]}."


def redact_args(args: Mapping[str, Any]) -> dict[str, Any]:
    out: dict[str, Any] = {}
    for key, value in args.items():
        out[key] = f"<{len(str(value))} chars>" if key in REDACTED_ARGS else redact(value)
    return out


class ToolDispatcher:
    def __init__(
        self,
        ctx: ToolContext,
        channel: str,
        model: str = "",
        extra_handlers: Mapping[str, ToolHandler] | None = None,
    ) -> None:
        self._ctx = ctx
        self._handlers: Mapping[str, ToolHandler] = {**HANDLERS, **(extra_handlers or {})}
        self._channel = channel
        self.model = model
        self._recent: deque[int] = deque()

    async def execute(self, call: ToolCall) -> c.ToolResult:
        started = time.monotonic_ns()
        args = normalize_args(dict(call.arguments))
        self._ctx.emit("tool.call", {"tool": call.name, "args": redact_args(args), "model": self.model})
        result = await self._run(call.name, args, started)
        self._ctx.emit(
            "tool.result",
            {
                "tool": call.name,
                "ok": result.ok,
                "error_code": result.error_code.value if result.error_code else None,
                "page_changed": result.page_changed,
                "new_url": result.new_url,
                # Lifted into the event's `latency_ms` by the session event sink (tool_duration_ms, ADR 0022).
                "latency_ms": max(0, (time.monotonic_ns() - started) // 1_000_000),
            },
        )
        return result

    async def _run(self, name: str, args: dict[str, Any], started: int) -> c.ToolResult:
        registered = all_tools().get(name)
        handler = self._handlers.get(name)
        if registered is None:
            return fail(c.ErrorCode.INVALID_ARGS, f"Unknown tool {name[:40]}.", started)
        if self._channel not in registered[1]:
            return fail(c.ErrorCode.NOT_AVAILABLE_IN_CHANNEL, f"{name} is not available here.", started)
        if handler is None:  # a contract tool with no handler in this build
            return fail(c.ErrorCode.NOT_AVAILABLE_IN_CHANNEL, f"{name} is not available yet.", started)
        if (problem := validation_error(name, args)) is not None:
            return fail(c.ErrorCode.INVALID_ARGS, problem, started)
        if self._rate_limited(started):
            return fail(c.ErrorCode.RATE_LIMITED, "Slow down: one action at a time.", started)
        try:
            return await handler.run(args, self._ctx)
        except Exception as exc:  # a tool call must never end the session
            log.error("tool.unexpected_error", tool=name, error=type(exc).__name__)
            return fail(c.ErrorCode.INTERNAL, "Something went wrong; try another way.", started)

    def _rate_limited(self, now: int) -> bool:
        while self._recent and now - self._recent[0] > RATE_LIMIT_WINDOW_NS:
            self._recent.popleft()
        if len(self._recent) >= RATE_LIMIT_ACTIONS:
            return True
        self._recent.append(now)
        return False
