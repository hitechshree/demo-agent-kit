"""Scripted agent for fake-provider runs: replays a scenario turn's `fake_agent` steps, one per model call.

Element targets (`role` + `name`/`name_regex`) are resolved to observation ids through a callback at call
time, so the scripted calls go through the real executor and guardrails exactly like a model's would.
"""

from __future__ import annotations

from collections.abc import Callable, Sequence
from dataclasses import dataclass
from typing import Any

from demo_evals.scenarios import AgentStep

# (role, name, name_regex) -> element id in the latest observation, or None
Resolver = Callable[[str, str | None, str | None], int | None]
UNRESOLVED_ELEMENT_ID = 9999  # executor answers ELEMENT_NOT_FOUND, as it would for a model's wrong id


@dataclass(frozen=True)
class ScriptedCall:
    tool: str
    args: dict[str, Any]


@dataclass(frozen=True)
class ScriptedReply:
    text: str


ScriptedAction = ScriptedCall | ScriptedReply | None


class ScriptedAgent:
    def __init__(self) -> None:
        self._pending: list[AgentStep] = []
        self.calls = 0

    def begin_turn(self, steps: Sequence[AgentStep]) -> None:
        self._pending = list(steps)

    def next_action(self, resolve: Resolver) -> ScriptedAction:
        """The next scripted step, or None when the turn's script is used up (the loop then ends the turn)."""
        self.calls += 1
        if not self._pending:
            return None
        step = self._pending.pop(0)
        if step.say is not None:
            self._pending.clear()  # a reply ends the turn
            return ScriptedReply(step.say)
        args = dict(step.args)
        if step.targets_element and step.role is not None:
            found = resolve(step.role, step.name, step.name_regex)
            args["element_id"] = found if found is not None else UNRESOLVED_ELEMENT_ID
        return ScriptedCall(step.tool or "", args)
