"""Session event sink for the live agent: string event types from the brain become contract events.

- the actor per type follows 01-contracts.md section 4;
- the current turn id (`t_0007`) is attached;
- a payload key `latency_ms` moves into the event's `latency_ms` field (tool.result -> tool_duration_ms);
- unknown types are logged and dropped, never sent;
- some events also drive the widget's `ui` / `chat` topics (booking link, lead captured).
Payloads are redacted by the event batcher (hard rule 12).
"""

from __future__ import annotations

from collections.abc import Callable, Mapping
from typing import Any, Protocol

import structlog

from demo_agent.contracts.models import EventActor, SessionEventType

log = structlog.get_logger(__name__)

AGENT_EVENTS = frozenset(
    {
        "tool.call",
        "qualification.recorded",
        "open_question",
        "lead.captured",
        "booking.offered",
        "booking.made",
        "handoff.requested",
    }
)


class EventRecorder(Protocol):
    """`EventBatcher.record`."""

    def __call__(
        self,
        event_type: SessionEventType,
        actor: EventActor,
        payload: Mapping[str, Any],
        *,
        turn_id: str | None = None,
        latency_ms: int | None = None,
    ) -> object: ...


UiPublish = Callable[[str, dict[str, Any]], None]  # (topic, message), fire-and-forget


def turn_ref(index: int) -> str:
    return f"t_{index:04d}"


class SessionEventSink:
    """Callable as the brain's `EventSink` (`(type, payload) -> None`); `emit` adds actor and latency."""

    def __init__(self, record: EventRecorder, ui: UiPublish | None = None) -> None:
        self._record = record
        self._ui = ui
        self.turn_id: str | None = None

    def __call__(self, event_type: str, payload: dict[str, Any]) -> None:
        self.emit(event_type, payload)

    def emit(
        self,
        event_type: str,
        payload: Mapping[str, Any],
        *,
        actor: EventActor | None = None,
        latency_ms: int | None = None,
    ) -> None:
        try:
            kind = SessionEventType(event_type)
        except ValueError:
            log.warning("session.unknown_event", event_type=event_type[:40])
            return
        body = dict(payload)
        lifted = body.pop("latency_ms", None)
        if latency_ms is None and isinstance(lifted, int) and not isinstance(lifted, bool):
            latency_ms = lifted
        who = actor or (EventActor.agent if event_type in AGENT_EVENTS else EventActor.system)
        try:
            self._record(kind, who, body, turn_id=self.turn_id, latency_ms=latency_ms)
        except Exception as exc:  # an event must never break a turn
            log.warning("session.event_record_failed", event_type=event_type, reason=type(exc).__name__)
        self._side_effects(event_type, body)

    def _side_effects(self, event_type: str, payload: Mapping[str, Any]) -> None:
        if self._ui is None:
            return
        if event_type == "booking.offered" and isinstance(link := payload.get("link"), str) and link:
            self._ui("ui", {"type": "show_booking", "url": link})
            self._ui("chat", {"text": link})
        elif event_type == "booking.made":
            self._ui("ui", {"type": "booking_made"})
        elif event_type == "lead.captured":
            self._ui("ui", {"type": "lead_captured"})
