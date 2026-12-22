"""Shared types for tool handlers (01-contracts.md section 1).

A handler gets arguments already validated against the contract schema (tools/dispatcher.py) and the session's
`ToolContext`. It never raises for a buyer-visible failure: it returns a `ToolResult` with an `error_code`.
"""

from __future__ import annotations

import time
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, field
from typing import Any, Protocol

from demo_agent.agent.playbooks import BrowserActions, PlaybookMatcher, PlaybookRunner
from demo_agent.agent.qualification import Qualification
from demo_agent.contracts import models as c

MAX_MESSAGE = 300

EventSink = Callable[[str, dict[str, Any]], None]


@dataclass(frozen=True)
class KnowledgeChunk:
    chunk_id: str
    doc_title: str
    heading_path: tuple[str, ...]
    text: str
    score: float = 0.0
    source_url: str | None = None


class KnowledgeSearch(Protocol):
    """Retrieval over the tenant's knowledge sources (knowledge/rag_client.py, task 1.8)."""

    async def search(self, query: str, top_k: int) -> Sequence[KnowledgeChunk]: ...


@dataclass(frozen=True)
class BookingOutcome:
    booked: bool
    link: str | None = None
    slot_iso: str | None = None
    message: str = ""


class Booking(Protocol):
    """Calendar booking (Integrations, Phase 3). Without a calendar integration it returns a booking link."""

    async def book(self, slot_iso: str | None) -> BookingOutcome: ...


@dataclass(frozen=True)
class StaticBookingLink:
    """No calendar integration: offer the tenant's booking link (01-contracts.md `book_meeting`)."""

    link: str | None

    async def book(self, slot_iso: str | None) -> BookingOutcome:
        if not self.link:
            return BookingOutcome(
                False, message="No booking link is configured; offer a human follow-up instead."
            )
        return BookingOutcome(False, link=self.link, slot_iso=slot_iso, message="Share this booking link.")


@dataclass(frozen=True)
class MeetingActionOutcome:
    ok: bool
    message: str
    code: c.ErrorCode | None = None


class MeetingControls(Protocol):
    """What the meeting tools act on (meeting/mode.py, ADR 0038). Present only in meeting sessions."""

    async def post_chat(self, text: str) -> MeetingActionOutcome: ...

    async def set_presence(self, state: str) -> MeetingActionOutcome: ...

    async def switch_output(self, mode: str) -> MeetingActionOutcome: ...

    async def leave_meeting(self, reason: str, goodbye_line: str | None) -> MeetingActionOutcome: ...


@dataclass
class SessionControl:
    """What the non-browser tools change on the session. The loop reads it after each tool call."""

    end_reason: str | None = None
    closing_line: str | None = None
    handoff_reason: str | None = None
    handoff_urgency: str | None = None
    retrieved: list[KnowledgeChunk] = field(default_factory=list)

    def new_turn(self) -> None:
        self.retrieved.clear()


@dataclass
class ToolContext:
    browser: BrowserActions
    emit: EventSink
    control: SessionControl = field(default_factory=SessionControl)
    qualification: Qualification | None = None
    knowledge: KnowledgeSearch | None = None
    booking: Booking = field(default_factory=lambda: StaticBookingLink(None))
    playbook_matcher: PlaybookMatcher | None = None
    playbook_runner: PlaybookRunner | None = None
    on_retrieved: Callable[[Sequence[KnowledgeChunk]], None] | None = None
    meeting: MeetingControls | None = None


class ToolHandler(Protocol):
    name: str

    async def run(self, args: dict[str, Any], ctx: ToolContext) -> c.ToolResult: ...


Handler = Callable[[dict[str, Any], ToolContext], Awaitable[c.ToolResult]]


def elapsed_ms(started_ns: int) -> int:
    return max(0, (time.monotonic_ns() - started_ns) // 1_000_000)


def ok(message: str, started_ns: int, data: Any | None = None) -> c.ToolResult:
    return c.ToolResult(
        ok=True,
        message=message[:MAX_MESSAGE],
        page_changed=False,
        duration_ms=elapsed_ms(started_ns),
        data=data,
    )


def fail(code: c.ErrorCode, message: str, started_ns: int, data: Any | None = None) -> c.ToolResult:
    return c.ToolResult(
        ok=False,
        message=message[:MAX_MESSAGE],
        page_changed=False,
        error_code=code,
        duration_ms=elapsed_ms(started_ns),
        data=data,
    )


@dataclass(frozen=True)
class BrowserTool:
    """A browser tool: the action executor validates ids, applies the guardrails and acts (hard rules 1-3)."""

    name: str

    async def run(self, args: dict[str, Any], ctx: ToolContext) -> c.ToolResult:
        return await ctx.browser.execute(self.name, args)


def meeting_result(outcome: MeetingActionOutcome | None, started_ns: int) -> c.ToolResult:
    """Tool result for a meeting action; `None` = the session is not in a meeting."""
    if outcome is None:
        return fail(c.ErrorCode.NOT_AVAILABLE_IN_CHANNEL, "This works only in a meeting.", started_ns)
    if outcome.ok:
        return ok(outcome.message, started_ns)
    return fail(outcome.code or c.ErrorCode.INTERNAL, outcome.message, started_ns)
