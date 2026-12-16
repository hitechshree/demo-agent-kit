"""Task 1.6: the 15 non-meeting tools and the dispatcher (schema validation, channel, rate limit)."""

from __future__ import annotations

from collections.abc import Sequence
from typing import Any

import pytest

from demo_agent import contracts as c
from demo_agent.agent import prompts
from demo_agent.agent.playbooks import Playbook, PlaybookMatcher, PlaybookRunner
from demo_agent.agent.qualification import Qualification
from demo_agent.providers.embeddings import FakeEmbeddings
from demo_agent.providers.llm import ToolCall
from demo_agent.tools import dispatcher as d
from demo_agent.tools.base import (
    BookingOutcome,
    KnowledgeChunk,
    SessionControl,
    StaticBookingLink,
    ToolContext,
)
from tests.unit.brain_fakes import FakeBrowser, built, element, result

NON_MEETING = {
    "navigate", "click", "type_text", "select_option", "scroll", "hover", "highlight", "wait", "observe",
    "run_playbook", "search_knowledge", "record_qualification", "book_meeting", "handoff_to_human",
    "end_session",
}  # fmt: skip


class Events:
    def __init__(self) -> None:
        self.items: list[tuple[str, dict[str, Any]]] = []

    def __call__(self, name: str, payload: dict[str, Any]) -> None:
        self.items.append((name, payload))

    def of(self, name: str) -> list[dict[str, Any]]:
        return [p for n, p in self.items if n == name]


class Knowledge:
    def __init__(self, chunks: Sequence[KnowledgeChunk] = (), fail: bool = False) -> None:
        self.chunks = chunks
        self.fail = fail
        self.queries: list[tuple[str, int]] = []

    async def search(self, query: str, top_k: int) -> Sequence[KnowledgeChunk]:
        self.queries.append((query, top_k))
        if self.fail:
            raise RuntimeError("down")
        return self.chunks


def make(
    channel: str = "widget", **ctx_args: Any
) -> tuple[d.ToolDispatcher, ToolContext, Events, FakeBrowser]:
    events = Events()
    browser = FakeBrowser(built("http://app.test/", element(1, "link", "Customers")))
    ctx = ToolContext(browser=browser, emit=events, **ctx_args)
    return d.ToolDispatcher(ctx, channel, model="fast/m"), ctx, events, browser


def data(res: c.ToolResult) -> dict[str, Any]:
    assert isinstance(res.data, dict)
    return res.data


async def run(disp: d.ToolDispatcher, name: str, **args: Any) -> c.ToolResult:
    return await disp.execute(ToolCall(id="1", name=name, arguments=args))


def test_every_tool_but_present_slides_has_a_handler() -> None:
    # present_slides is task 2.4's handler, plugged in at the HOOK in tools/dispatcher.py (ADR 0038)
    meeting = {"send_meeting_chat", "set_presence", "switch_output", "leave_meeting"}
    assert set(d.HANDLERS) == NON_MEETING | meeting


@pytest.mark.parametrize(
    ("tool", "args"),
    [
        ("navigate", {"page_key": "customers.list"}),
        ("click", {"element_id": 1}),
        ("type_text", {"element_id": 1, "text": "Acme"}),
        ("select_option", {"element_id": 1, "value": "Q3"}),
        ("scroll", {"direction": "down"}),
        ("hover", {"element_id": 1}),
        ("highlight", {"element_id": 1, "label": "Here"}),
        ("wait", {"ms": 200}),
        ("observe", {}),
    ],
)
async def test_browser_tools_go_to_the_executor(tool: str, args: dict[str, Any]) -> None:
    disp, _, events, browser = make()
    res = await run(disp, tool, **args)
    assert res.ok and browser.executed == [(tool, args)]
    assert [n for n, _ in events.items] == ["tool.call", "tool.result"]


async def test_bracketed_element_id_is_normalised_before_validation() -> None:
    disp, _, _, browser = make()
    assert (await run(disp, "click", element_id="[12]")).ok
    assert browser.executed == [("click", {"element_id": 12})]


@pytest.mark.parametrize(
    ("tool", "args"),
    [
        ("click", {}),
        ("wait", {"ms": 50}),
        ("scroll", {"amount_px": 99999}),
        ("search_knowledge", {"query": "x", "top_k": 20}),
        ("end_session", {"reason": "bored"}),
        ("highlight", {"element_id": 1, "label": "x" * 61}),
    ],
)
async def test_schema_violations_are_invalid_args_and_not_executed(tool: str, args: dict[str, Any]) -> None:
    disp, _, _, browser = make()
    res = await run(disp, tool, **args)
    assert res.error_code == c.ErrorCode.INVALID_ARGS and browser.executed == []
    assert res.message.startswith("Invalid")


async def test_unknown_tool_and_meeting_tool_outside_meeting() -> None:
    disp, *_ = make()
    assert (await run(disp, "rm_rf")).error_code == c.ErrorCode.INVALID_ARGS
    res = await run(disp, "send_meeting_chat", text="hi")
    assert res.error_code == c.ErrorCode.NOT_AVAILABLE_IN_CHANNEL


async def test_rate_limit_after_ten_actions_in_five_seconds() -> None:
    disp, *_ = make()
    codes = [(await run(disp, "wait", ms=100)).error_code for _ in range(11)]
    assert codes[:10] == [None] * 10 and codes[10] == c.ErrorCode.RATE_LIMITED


async def test_tool_call_event_redacts_typed_text() -> None:
    disp, _, events, _ = make()
    await run(disp, "type_text", element_id=1, text="jane@acme.com")
    args = events.of("tool.call")[0]["args"]
    assert args["text"] == "<13 chars>" and "jane" not in str(events.items)


async def test_handler_exception_becomes_internal() -> None:
    disp, ctx, *_ = make()

    class Boom(FakeBrowser):
        async def execute(self, tool: str, raw_args: dict[str, Any]) -> c.ToolResult:
            raise RuntimeError("boom")

    ctx.browser = Boom(built("http://x/"))
    assert (await run(disp, "click", element_id=1)).error_code == c.ErrorCode.INTERNAL


# ------------------------------------------------------------------ knowledge

CHUNK = KnowledgeChunk("ch1", "Pricing", ("Plans",), "Growth is $49 per seat.")


async def test_search_knowledge_returns_chunks_and_notifies_filter() -> None:
    seen: list[str] = []
    know = Knowledge([CHUNK])
    disp, ctx, events, _ = make(
        knowledge=know, on_retrieved=lambda chunks: seen.extend(c.text for c in chunks)
    )
    res = await run(disp, "search_knowledge", query="price")
    assert res.ok and data(res)["chunks"][0]["chunk_id"] == "ch1"
    assert know.queries == [("price", 5)] and seen == ["Growth is $49 per seat."]
    assert ctx.control.retrieved == [CHUNK]
    assert events.of("knowledge.retrieved") == [{"query": "price", "chunk_ids": ["ch1"]}]


async def test_search_knowledge_empty_failure_and_missing() -> None:
    disp, *_ = make(knowledge=Knowledge())
    assert "will-confirm" in (await run(disp, "search_knowledge", query="x")).message
    disp, *_ = make(knowledge=Knowledge(fail=True))
    assert (await run(disp, "search_knowledge", query="x")).error_code == c.ErrorCode.INTERNAL
    disp, *_ = make()
    assert (await run(disp, "search_knowledge", query="x")).error_code == c.ErrorCode.INTERNAL


# ------------------------------------------------------------------ qualification


async def test_record_qualification_valid_and_unknown_field() -> None:
    q = Qualification(prompts.Persona().qualification_fields)
    disp, _, events, _ = make(qualification=q)
    assert (await run(disp, "record_qualification", field="role", value="Head of Sales", confidence=0.9)).ok
    assert events.of("qualification.recorded")[0] == {
        "field": "role",
        "value": "Head of Sales",
        "confidence": 0.9,
    }
    bad = await run(disp, "record_qualification", field="salary", value="1")
    assert bad.error_code == c.ErrorCode.INVALID_ARGS and "role" in bad.message
    disp, *_ = make()
    assert (
        await run(disp, "record_qualification", field="role", value="x")
    ).error_code == c.ErrorCode.INVALID_ARGS


# ------------------------------------------------------------------ booking, handoff, end


async def test_book_meeting_link_booked_bad_slot_and_none() -> None:
    disp, _, events, _ = make(booking=StaticBookingLink("https://cal.example/acme"))
    res = await run(disp, "book_meeting")
    assert res.ok and data(res)["link"] == "https://cal.example/acme"
    assert events.of("booking.offered")
    assert (await run(disp, "book_meeting", slot_iso="next tuesday")).error_code == c.ErrorCode.INVALID_ARGS

    class Calendar:
        async def book(self, slot_iso: str | None) -> BookingOutcome:
            return BookingOutcome(True, slot_iso=slot_iso)

    disp, _, events, _ = make(booking=Calendar())
    assert (await run(disp, "book_meeting", slot_iso="2026-12-20T10:00:00+05:30")).ok
    assert events.of("booking.made")[0]["slot"] == "2026-12-20T10:00:00+05:30"
    disp, *_ = make()
    assert (await run(disp, "book_meeting")).error_code == c.ErrorCode.INTERNAL

    class Broken:
        async def book(self, slot_iso: str | None) -> BookingOutcome:
            raise RuntimeError("x")

    disp, *_ = make(booking=Broken())
    assert (await run(disp, "book_meeting")).error_code == c.ErrorCode.INTERNAL


async def test_handoff_and_end_session_update_control() -> None:
    control = SessionControl()
    disp, _, events, _ = make(control=control)
    assert (await run(disp, "handoff_to_human", reason="wants a contract", urgency="high")).ok
    assert events.of("handoff.requested") == [{"reason": "wants a contract", "urgency": "high"}]
    assert (await run(disp, "end_session", reason="buyer_done", closing_line="Thanks!")).ok
    assert control.end_reason == "buyer_done" and control.closing_line == "Thanks!"
    control.retrieved.append(CHUNK)
    control.new_turn()
    assert control.retrieved == []


# ------------------------------------------------------------------ playbooks


async def test_run_playbook_ok_unknown_failed_and_missing() -> None:
    pb = Playbook.model_validate({"id": "pb1", "intent": "Open customers",
                                  "steps": [{"tool": "observe", "args": {}}]})  # fmt: skip
    events = Events()
    browser = FakeBrowser(built("http://app.test/"))
    runner = PlaybookRunner(browser, events)
    disp, ctx, _, _ = make(playbook_matcher=PlaybookMatcher([pb], FakeEmbeddings()), playbook_runner=runner)
    assert (await run(disp, "run_playbook", playbook_id="pb1")).ok
    bad = await run(disp, "run_playbook", playbook_id="nope")
    assert bad.error_code == c.ErrorCode.INVALID_ARGS and "pb1" in bad.message
    failing = Playbook.model_validate({"id": "pb2", "intent": "x", "steps": [],
                                       "success_check": {"url_glob": "/never"}})  # fmt: skip
    ctx.playbook_matcher = PlaybookMatcher([failing], FakeEmbeddings())
    res = await run(disp, "run_playbook", playbook_id="pb2")
    assert res.error_code == c.ErrorCode.PLAYBOOK_FAILED and data(res)["failed_step"] == 0
    disp, *_ = make()
    assert (await run(disp, "run_playbook", playbook_id="pb1")).error_code == c.ErrorCode.INVALID_ARGS
    _ = result
