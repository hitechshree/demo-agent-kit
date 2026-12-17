"""`record_qualification` tool: stores one qualification answer (04-worker.md section 9.3)."""

from __future__ import annotations

import time
from dataclasses import dataclass
from typing import Any

from demo_agent.contracts import models as c
from demo_agent.telemetry.redact import redact_text
from demo_agent.tools.base import ToolContext, fail, ok


@dataclass(frozen=True)
class RecordQualification:
    name: str = "record_qualification"

    async def run(self, args: dict[str, Any], ctx: ToolContext) -> c.ToolResult:
        started = time.monotonic_ns()
        if ctx.qualification is None:
            return fail(c.ErrorCode.INVALID_ARGS, "Qualification is not enabled for this persona.", started)
        confidence = args.get("confidence")
        result = ctx.qualification.record(
            str(args["field"]), str(args["value"]), None if confidence is None else float(confidence)
        )
        if not result.ok:
            return fail(c.ErrorCode.INVALID_ARGS, result.message, started)
        stored = ctx.qualification.value(result.field)
        ctx.emit(
            "qualification.recorded",
            {
                "field": result.field,
                "value": redact_text(stored.value if stored else str(args["value"]))[:200],
                "confidence": stored.confidence if stored else None,
            },
        )
        return ok(f"Recorded {result.field}.", started)


TOOL = RecordQualification()
