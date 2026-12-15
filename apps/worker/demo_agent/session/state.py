"""Worker lifecycle states and timings (04-worker.md section 1)."""

from __future__ import annotations

from dataclasses import dataclass
from enum import StrEnum


class Phase(StrEnum):
    STARTING = "starting"
    WARMING = "warming"
    READY = "ready"
    ASSIGNED = "assigned"
    LIVE = "live"
    ENDING = "ending"
    EXITED = "exited"
    FAILED = "failed"


ALLOWED: dict[Phase, frozenset[Phase]] = {
    Phase.STARTING: frozenset({Phase.WARMING, Phase.FAILED}),
    Phase.WARMING: frozenset({Phase.READY, Phase.FAILED}),
    Phase.READY: frozenset({Phase.ASSIGNED, Phase.EXITED, Phase.FAILED}),
    Phase.ASSIGNED: frozenset({Phase.LIVE, Phase.FAILED}),
    Phase.LIVE: frozenset({Phase.ENDING}),
    Phase.ENDING: frozenset({Phase.EXITED}),
    Phase.EXITED: frozenset(),
    Phase.FAILED: frozenset(),
}


class IllegalTransitionError(RuntimeError):
    """A transition the state machine does not allow (a bug, never caused by input)."""


@dataclass(frozen=True)
class Timings:
    """Budgets in seconds. Every one is enforced with a timeout in `lifecycle.py`."""

    connect_s: float = 20.0
    warm_s: float = 15.0
    assign_s: float = 4.0
    ending_s: float = 60.0
    heartbeat_s: float = 5.0
    heartbeat_ttl_s: int = 15
    sigterm_grace_s: float = 10.0
    event_flush_s: float = 2.0


class StateMachine:
    """Current phase plus the history of phases entered; only the transitions of section 1 are accepted."""

    def __init__(self) -> None:
        self._phase = Phase.STARTING
        self._history: list[Phase] = [Phase.STARTING]

    @property
    def phase(self) -> Phase:
        return self._phase

    @property
    def history(self) -> tuple[Phase, ...]:
        return tuple(self._history)

    def go(self, target: Phase) -> None:
        if target not in ALLOWED[self._phase]:
            raise IllegalTransitionError(f"{self._phase} -> {target}")
        self._phase = target
        self._history.append(target)

    @property
    def exit_code(self) -> int:
        return 1 if self._phase is Phase.FAILED else 0
