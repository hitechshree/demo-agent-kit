"""`book_meeting` tool: books a slot, or returns the booking link when there is no calendar integration."""

from __future__ import annotations

import time
from dataclasses import dataclass
from datetime import datetime
from typing import Any

import structlog

from demo_agent.contracts import models as c
from demo_agent.tools.base import ToolContext, fail, ok

log = structlog.get_logger(__name__)


@dataclass(frozen=True)
class BookMeeting:
    name: str = "book_meeting"

    async def run(self, args: dict[str, Any], ctx: ToolContext) -> c.ToolResult:
        started = time.monotonic_ns()
        slot = args.get("slot_iso")
        if slot is not None:
            try:
                datetime.fromisoformat(str(slot))
            except ValueError:
                return fail(c.ErrorCode.INVALID_ARGS, "slot_iso must be an ISO 8601 date-time.", started)
        try:
            outcome = await ctx.booking.book(None if slot is None else str(slot))
        except Exception as exc:
            log.warning("booking.failed", reason=type(exc).__name__)
            return fail(c.ErrorCode.INTERNAL, "Booking failed; offer a human follow-up instead.", started)
        payload = {"slot": outcome.slot_iso, "link": outcome.link}
        ctx.emit("booking.made" if outcome.booked else "booking.offered", payload)
        if outcome.booked:
            return ok(f"Booked {outcome.slot_iso}. Confirm it to the buyer.", started, payload)
        if outcome.link:
            return ok("Offer this booking link; it is shown on screen and in the chat.", started, payload)
        return fail(c.ErrorCode.INTERNAL, outcome.message or "Booking is not available.", started)


TOOL = BookMeeting()
