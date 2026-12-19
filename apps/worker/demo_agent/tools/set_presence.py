"""`set_presence` tool (01-contracts.md 1.1, meeting channel only): Pause or resume."""

from __future__ import annotations

import time
from dataclasses import dataclass
from typing import Any

from demo_agent.contracts import models as c
from demo_agent.tools.base import ToolContext, meeting_result


@dataclass(frozen=True)
class SetPresence:
    name: str = "set_presence"

    async def run(self, args: dict[str, Any], ctx: ToolContext) -> c.ToolResult:
        started = time.monotonic_ns()
        if ctx.meeting is None:
            return meeting_result(None, started)
        return meeting_result(await ctx.meeting.set_presence(str(args["state"])), started)


TOOL = SetPresence()
