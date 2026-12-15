"""`run_playbook` tool: runs a published playbook of the app step by step through the action executor."""

from __future__ import annotations

import time
from dataclasses import dataclass
from typing import Any

from demo_agent.contracts import models as c
from demo_agent.tools.base import ToolContext, fail, ok


@dataclass(frozen=True)
class RunPlaybook:
    name: str = "run_playbook"

    async def run(self, args: dict[str, Any], ctx: ToolContext) -> c.ToolResult:
        started = time.monotonic_ns()
        if ctx.playbook_matcher is None or ctx.playbook_runner is None:
            return fail(c.ErrorCode.INVALID_ARGS, "No playbooks are published for this app.", started)
        playbook = ctx.playbook_matcher.by_id(str(args["playbook_id"]))
        if playbook is None:
            valid = ", ".join(p.id for p in ctx.playbook_matcher.playbooks) or "none"
            return fail(c.ErrorCode.INVALID_ARGS, f"Unknown playbook_id. Valid: {valid}.", started)
        params = {str(k): str(v) for k, v in (args.get("params") or {}).items()}
        result = await ctx.playbook_runner.run(playbook, params)
        data = {"playbook_id": result.playbook_id, "steps_done": result.steps_done}
        if result.ok:
            return ok(result.summary, started, data)
        data["failed_step"] = result.failed_step
        return fail(c.ErrorCode.PLAYBOOK_FAILED, result.summary, started, data)


TOOL = RunPlaybook()
