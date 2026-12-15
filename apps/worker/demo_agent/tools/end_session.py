"""`end_session` tool: ends the demo after the closing line is spoken."""

from __future__ import annotations

import time
from dataclasses import dataclass
from typing import Any

from demo_agent.contracts import models as c
from demo_agent.tools.base import ToolContext, ok

MAX_CLOSING = 300


@dataclass(frozen=True)
class EndSession:
    name: str = "end_session"

    async def run(self, args: dict[str, Any], ctx: ToolContext) -> c.ToolResult:
        started = time.monotonic_ns()
        ctx.control.end_reason = str(args["reason"])
        closing = args.get("closing_line")
        ctx.control.closing_line = None if closing is None else str(closing)[:MAX_CLOSING]
        return ok("The session will end after your closing line.", started)


TOOL = EndSession()
