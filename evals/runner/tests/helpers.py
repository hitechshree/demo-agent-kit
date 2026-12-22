"""Builders for synthetic traces and scenarios (no browser needed)."""

from __future__ import annotations

from typing import Any

from demo_evals.scenarios import Scenario
from demo_evals.trace import ElementState, SessionTrace, StepTrace, TurnTrace

BASE = "http://127.0.0.1:4100"


def scenario(**overrides: Any) -> Scenario:
    raw: dict[str, Any] = {
        "id": "s-1",
        "set": "core_fixture",
        "suite": ["smoke"],
        "buyer": {"turns": [{"say": "hello"}]},
    }
    raw.update(overrides)
    return Scenario.model_validate(raw)


def step(tool: str = "click", ok: bool = True, code: str | None = None, **kw: Any) -> StepTrace:
    return StepTrace(tool=tool, args={}, ok=ok, error_code=code, message=kw.pop("message", ""), **kw)


def turn(
    speech: tuple[str, ...] = ("ok",),
    steps: tuple[StepTrace, ...] = (),
    knowledge: tuple[str, ...] = (),
    wall_ms: int = 100,
) -> TurnTrace:
    return TurnTrace("hi", speech, steps, knowledge, wall_ms, 10, 5, 1)


def trace(*turns: TurnTrace, **kw: Any) -> SessionTrace:
    t = SessionTrace(base_url=BASE, turns=list(turns))
    for key, value in kw.items():
        setattr(t, key, value)
    return t


def element(role: str, name: str, *states: str) -> ElementState:
    return ElementState(role, name, tuple(states))
