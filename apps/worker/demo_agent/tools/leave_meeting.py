"""`leave_meeting` tool (01-contracts.md 1.1, meeting only): say the goodbye line, then leave."""

from __future__ import annotations

import time
from dataclasses import dataclass
from typing import Any

from demo_agent.contracts import models as c
from demo_agent.tools.base import ToolContext, meeting_result


def _goodbye(args: dict[str, Any]) -> str | None:
    line = args.get("goodbye_line")
    if line is None:
        return None
    return str(line).strip()[:300] or None


@dataclass(frozen=True)
class LeaveMeeting:
    name: str = "leave_meeting"

    async def run(self, args: dict[str, Any], ctx: ToolContext) -> c.ToolResult:
        started = time.monotonic_ns()
        if ctx.meeting is None:
            return meeting_result(None, started)
        return meeting_result(await ctx.meeting.leave_meeting(str(args["reason"]), _goodbye(args)), started)


TOOL = LeaveMeeting()
