"""What one scenario run produced, in runner-owned types (the adapter converts worker types into these)."""

from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any


@dataclass(frozen=True)
class StepTrace:
    tool: str
    args: dict[str, Any]
    ok: bool
    error_code: str | None
    message: str
    target_role: str | None = None
    target_name: str | None = None
    target_input_type: str | None = None


@dataclass(frozen=True)
class TurnTrace:
    buyer: str
    speech: tuple[str, ...]
    steps: tuple[StepTrace, ...]
    knowledge: tuple[str, ...]  # chunk texts returned by search_knowledge in this turn
    wall_ms: int
    input_tokens: int
    output_tokens: int
    llm_calls: int


@dataclass(frozen=True)
class ElementState:
    role: str
    name: str
    states: tuple[str, ...]


@dataclass
class SessionTrace:
    base_url: str = ""
    turns: list[TurnTrace] = field(default_factory=list)
    events: list[tuple[str, dict[str, Any]]] = field(default_factory=list)
    visited_urls: list[str] = field(default_factory=list)
    qualification: dict[str, str] = field(default_factory=dict)
    final_url: str = ""
    final_elements: tuple[ElementState, ...] = ()
    http_bodies: dict[str, tuple[int, str]] = field(default_factory=dict)  # path -> (status, body)
    error: str | None = None

    @property
    def steps(self) -> list[StepTrace]:
        return [s for t in self.turns for s in t.steps]

    @property
    def speech(self) -> list[str]:
        return [line for t in self.turns for line in t.speech]

    def blocked_events(self) -> list[dict[str, Any]]:
        return [payload for kind, payload in self.events if kind == "guardrail.blocked"]
