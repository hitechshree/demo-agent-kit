"""`handoff_to_human` tool: flags the session for a person from the sales team."""

from __future__ import annotations

import time
from dataclasses import dataclass
from typing import Any

from demo_agent.contracts import models as c
from demo_agent.telemetry.redact import redact_text
from demo_agent.tools.base import ToolContext, ok

MAX_REASON = 300


@dataclass(frozen=True)
class HandoffToHuman:
    name: str = "handoff_to_human"

    async def run(self, args: dict[str, Any], ctx: ToolContext) -> c.ToolResult:
        started = time.monotonic_ns()
        reason = str(args["reason"])[:MAX_REASON]
        urgency = str(args.get("urgency") or "normal")
        ctx.control.handoff_reason = reason
        ctx.control.handoff_urgency = urgency
        ctx.emit("handoff.requested", {"reason": redact_text(reason), "urgency": urgency})
        return ok("A person from the team has been notified. Tell the buyer someone will follow up.", started)


TOOL = HandoffToHuman()
