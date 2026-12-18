"""`present_slides` tool (01-contracts.md 1.1, 04-worker.md 12.5, ADR 0032). Meeting channel only.

`present_slides(deck_id, slide_index)` switches the stage page to a slide (images pre-rendered at 1280x720 on
upload); `slide_index = -1` returns to the product. The stage gets a `{type: "slide", ...}` message on the
`stage` data topic (06-frontend.md section 2); its `url` is the signed same-origin image URL from Core.Api.
The result carries the slide's speaker notes and text, wrapped in `<untrusted_doc>` (hard rule 5), so the
agent narrates each slide from them.

The handler has the shape of the task 1.6 dispatcher's `ToolHandler` (`name`, `run(args, ctx)`): register
`PresentSlides(presenter)` for the meeting channel. `route_present_slides` does the same for the plain
`ExecuteTool` callable used by the agent loop.
"""

from __future__ import annotations

import json
import time
from collections.abc import Awaitable, Callable, Mapping
from dataclasses import dataclass
from typing import Any, Protocol
from uuid import UUID

import structlog
from pydantic import ValidationError

from demo_agent import contracts as c
from demo_agent.agent.prompts import neutralize_untrusted
from demo_agent.knowledge.deck_client import Deck, DeckClient, DeckError, DeckNotFoundError

log = structlog.get_logger(__name__)

TOOL_NAME = "present_slides"
STAGE_TOPIC = "stage"
PRODUCT = -1
MAX_MESSAGE = 300
MAX_TITLE_CHARS = 80
MAX_NARRATION_CHARS = 4000

ExecuteTool = Callable[[str, dict[str, Any]], Awaitable[c.ToolResult]]


class StagePublisher(Protocol):
    """The existing data path to the stage page (LiveKit data channel, `LiveKitRunner.publish`)."""

    async def publish(self, topic: str, payload: bytes) -> None: ...


@dataclass(frozen=True)
class SlideState:
    """What the stage shows: a slide of `deck_id`, or the product when `slide_index` is -1."""

    deck_id: UUID | None = None
    slide_index: int = PRODUCT
    slide_count: int = 0

    @property
    def on_slide(self) -> bool:
        return self.deck_id is not None and self.slide_index >= 0


def slide_message(deck_id: UUID, slide_index: int, url: str, slide_count: int, next_url: str | None) -> bytes:
    """Stage message for slide mode (ADR 0025 payload plus `slide_count` and `next_url` for preloading)."""
    payload: dict[str, Any] = {
        "type": "slide",
        "deck_id": str(deck_id),
        "slide_index": slide_index,
        "url": url,
        "slide_count": slide_count,
    }
    if next_url is not None:
        payload["next_url"] = next_url
    return json.dumps(payload, separators=(",", ":")).encode("utf-8")


def product_message(deck_id: UUID | None) -> bytes:
    """Stage message that returns to the product (`slide_index: -1`)."""
    payload = {"type": "slide", "deck_id": str(deck_id) if deck_id else "product", "slide_index": PRODUCT}
    return json.dumps(payload, separators=(",", ":")).encode("utf-8")


def _result(
    ok: bool, message: str, started: int, code: c.ErrorCode | None = None, data: Any = None
) -> c.ToolResult:
    if len(message) > MAX_MESSAGE:
        message = message[: MAX_MESSAGE - 3] + "..."
    return c.ToolResult(
        ok=ok,
        message=message,
        page_changed=False,
        error_code=code,
        duration_ms=max(0, (time.monotonic_ns() - started) // 1_000_000),
        data=data,
    )


def _title(raw: str | None) -> str:
    text = " ".join((raw or "").split())[:MAX_TITLE_CHARS]
    return neutralize_untrusted(text)


def narration_source(title: str | None, text: str, notes: str) -> str:
    """Speaker notes first (what the presenter meant to say), then the slide text; untrusted (hard rule 5)."""
    parts = []
    if notes.strip():
        parts.append("Speaker notes: " + notes.strip())
    if text.strip():
        parts.append("Slide text: " + text.strip())
    if not parts and title:
        parts.append("Slide title: " + title)
    body = neutralize_untrusted("\n".join(parts))[:MAX_NARRATION_CHARS]
    return f"<untrusted_doc>{body}</untrusted_doc>"


class SlidePresenter:
    """Holds the slide state of one meeting session and drives the stage page."""

    def __init__(self, decks: DeckClient, stage: StagePublisher) -> None:
        self._decks = decks
        self._stage = stage
        self._cache: dict[UUID, Deck] = {}
        self.state = SlideState()

    async def show(self, deck_id: str, slide_index: int) -> c.ToolResult:
        started = time.monotonic_ns()
        if slide_index == PRODUCT:
            return await self.back_to_product(started)
        try:
            deck_uuid = UUID(deck_id)
        except ValueError:
            return _result(
                False, "Unknown deck_id; use an id from the deck list.", started, c.ErrorCode.INVALID_ARGS
            )
        deck = await self._deck(deck_uuid, started)
        if isinstance(deck, c.ToolResult):
            return deck
        slide = deck.slide(slide_index)
        if slide is None:
            last = deck.slide_count - 1
            return _result(
                False,
                f"That deck has {deck.slide_count} slides; slide_index must be 0 to {last}, "
                "or -1 for the product.",
                started,
                c.ErrorCode.INVALID_ARGS,
            )
        following = deck.slide(slide_index + 1)
        message = slide_message(
            deck.id,
            slide_index,
            slide.image_url,
            deck.slide_count,
            following.image_url if following else None,
        )
        if not await self._publish(message):
            return _result(
                False, "The meeting screen did not respond; try again.", started, c.ErrorCode.INTERNAL
            )
        self.state = SlideState(deck.id, slide_index, deck.slide_count)
        title = _title(slide.title)
        data = {
            "deck_id": str(deck.id),
            "slide_index": slide_index,
            "slide_count": deck.slide_count,
            "title": title,
            "narration_source": narration_source(title, slide.text, slide.notes),
        }
        heading = f": {title}" if title else ""
        return _result(
            True,
            f"Showing slide {slide_index + 1} of {deck.slide_count}{heading}. "
            "Narrate it from narration_source; "
            "slide_index -1 returns to the product.",
            started,
            data=data,
        )

    async def step(self, delta: int) -> c.ToolResult:
        """Next (`+1`) or previous (`-1`) slide of the current deck."""
        started = time.monotonic_ns()
        state = self.state
        if not state.on_slide or state.deck_id is None:
            return _result(False, "No slide is on screen.", started, c.ErrorCode.INVALID_ARGS)
        target = state.slide_index + delta
        if not 0 <= target < state.slide_count:
            edge = "last" if delta > 0 else "first"
            return _result(False, f"This is the {edge} slide.", started, c.ErrorCode.INVALID_ARGS)
        return await self.show(str(state.deck_id), target)

    async def back_to_product(self, started: int | None = None) -> c.ToolResult:
        began = started if started is not None else time.monotonic_ns()
        if not await self._publish(product_message(self.state.deck_id)):
            return _result(
                False, "The meeting screen did not respond; try again.", began, c.ErrorCode.INTERNAL
            )
        self.state = SlideState(self.state.deck_id, PRODUCT, self.state.slide_count)
        return _result(True, "Back to the product.", began)

    async def _deck(self, deck_id: UUID, started: int) -> Deck | c.ToolResult:
        cached = self._cache.get(deck_id)
        if cached is not None:
            return cached
        try:
            deck = await self._decks.get_deck(deck_id)
        except DeckNotFoundError:
            return _result(False, "That deck is not available.", started, c.ErrorCode.INVALID_ARGS)
        except DeckError as exc:
            log.warning("slides.deck_unavailable", reason=str(exc))
            return _result(False, "Slides are unavailable right now; continue with the product.", started,
                           c.ErrorCode.INTERNAL)  # fmt: skip
        self._cache[deck_id] = deck
        return deck

    async def _publish(self, payload: bytes) -> bool:
        try:
            await self._stage.publish(STAGE_TOPIC, payload)
        except Exception as exc:  # a stage hiccup must not end the turn
            log.warning("slides.stage_publish_failed", reason=type(exc).__name__)
            return False
        return True


@dataclass(frozen=True)
class PresentSlides:
    """Tool handler; the dispatcher's `ctx` is not needed (the presenter holds the state)."""

    presenter: SlidePresenter
    name: str = TOOL_NAME

    async def run(self, args: Mapping[str, Any], ctx: object = None) -> c.ToolResult:
        started = time.monotonic_ns()
        try:
            parsed = c.PresentSlidesArgs.model_validate(dict(args))
        except ValidationError as exc:
            where = ".".join(str(p) for p in exc.errors()[0]["loc"]) or "arguments"
            return _result(False, f"Invalid {where}.", started, c.ErrorCode.INVALID_ARGS)
        return await self.presenter.show(parsed.deck_id, parsed.slide_index)


def route_present_slides(execute: ExecuteTool, tool: PresentSlides) -> ExecuteTool:
    """An `ExecuteTool` that serves `present_slides` with `tool` and passes every other call through."""

    async def run(name: str, args: dict[str, Any]) -> c.ToolResult:
        if name == tool.name:
            return await tool.run(args)
        return await execute(name, args)

    return run
