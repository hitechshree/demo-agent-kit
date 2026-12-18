"""Fakes shared by the agent-brain tests (task 1.6): a scripted browser and observation builders."""

from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass, field
from datetime import UTC, datetime
from typing import Any

from demo_agent import contracts as c
from demo_agent.browser.observation import BuiltObservation


def element(eid: int, role: str, name: str, states: tuple[str, ...] = ()) -> c.ObservedElement:
    return c.ObservedElement(
        id=eid,
        role=role,
        name=name,
        states=[c.ElementState(s) for s in states],
        in_viewport=True,
        bbox=[0.0, 0.0, 10.0, 10.0],
    )


def built(url: str, *elements: c.ObservedElement) -> BuiltObservation:
    obs = c.Observation(
        url=url,
        title="T",
        elements=list(elements),
        truncated=False,
        scroll=c.ScrollPosition(y=0, max_y=0),
        dialogs=[],
        observed_at=datetime.now(UTC),
    )
    lines = "\n".join(f'[{e.id}] {e.role} "{e.name}"' for e in elements)
    return BuiltObservation(observation=obs, text=f"URL: {url}\nELEMENTS:\n{lines}")


def result(ok: bool = True, code: c.ErrorCode | None = None, message: str = "done") -> c.ToolResult:
    return c.ToolResult(ok=ok, message=message, page_changed=False, error_code=code, duration_ms=1)


@dataclass
class FakeBrowser:
    """Screens change according to `on_execute(tool, args, browser)`; every call is recorded."""

    screen: BuiltObservation
    on_execute: Callable[[str, dict[str, Any], FakeBrowser], c.ToolResult] | None = None
    executed: list[tuple[str, dict[str, Any]]] = field(default_factory=list)
    observed: int = 0

    async def observe(self, last_action: c.LastAction | None = None) -> BuiltObservation:
        self.observed += 1
        return self.screen

    async def execute(self, tool: str, raw_args: dict[str, Any]) -> c.ToolResult:
        self.executed.append((tool, raw_args))
        if self.on_execute is None:
            return result()
        return self.on_execute(tool, raw_args, self)
