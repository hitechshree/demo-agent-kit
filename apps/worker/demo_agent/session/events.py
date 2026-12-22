"""Session events (01-contracts.md section 4) batched to Core.Api: every 2 s, at most 200 per batch, and at
end.

Payloads are redacted (hard rule 12) before they leave the worker. Every event is also kept for the
end-of-session
artefacts (transcript and action log), bounded by `MAX_KEPT_EVENTS`.
"""

from __future__ import annotations

import asyncio
import contextlib
from collections.abc import Awaitable, Callable, Mapping
from datetime import UTC, datetime
from typing import Any
from uuid import UUID

import structlog

from demo_agent.contracts.models import EventActor, SessionEvent, SessionEventBatch, SessionEventType
from demo_agent.session.ids import uuid7
from demo_agent.telemetry.redact import redact

log = structlog.get_logger(__name__)

MAX_BATCH = 200
MAX_PENDING = 5_000
MAX_KEPT_EVENTS = 20_000
PUBLISH_ATTEMPTS = 3
RETRY_DELAY_S = 0.5

Publish = Callable[[SessionEventBatch], Awaitable[None]]


class EventBatcher:
    """Collects events and publishes them in batches. `record` never blocks and never raises."""

    def __init__(
        self,
        session_id: UUID,
        tenant_id: UUID,
        publish: Publish,
        interval_s: float = 2.0,
        clock: Callable[[], datetime] = lambda: datetime.now(UTC),
    ) -> None:
        self._session_id = session_id
        self._tenant_id = tenant_id
        self._publish = publish
        self._interval_s = interval_s
        self._clock = clock
        self._pending: list[SessionEvent] = []
        self._kept: list[SessionEvent] = []
        self._full = asyncio.Event()
        self._lock = asyncio.Lock()
        self._task: asyncio.Task[None] | None = None
        self.dropped = 0
        self.published = 0

    @property
    def events(self) -> tuple[SessionEvent, ...]:
        return tuple(self._kept)

    def record(
        self,
        event_type: SessionEventType,
        actor: EventActor,
        payload: Mapping[str, Any],
        *,
        turn_id: str | None = None,
        latency_ms: int | None = None,
    ) -> SessionEvent:
        event = SessionEvent(
            event_id=uuid7(),
            session_id=self._session_id,
            turn_id=turn_id,
            ts=self._clock(),
            type=event_type,
            actor=actor,
            payload=redact(dict(payload)),
            latency_ms=latency_ms if latency_ms is None or latency_ms >= 0 else None,
        )
        if len(self._pending) >= MAX_PENDING:
            self._pending.pop(0)
            self.dropped += 1
        self._pending.append(event)
        if len(self._kept) < MAX_KEPT_EVENTS:
            self._kept.append(event)
        if len(self._pending) >= MAX_BATCH:
            self._full.set()
        return event

    def start(self) -> None:
        if self._task is None:
            self._task = asyncio.create_task(self._run(), name="event-batcher")

    async def close(self) -> None:
        """Stop the timer and send everything still pending."""
        if self._task is not None:
            self._task.cancel()
            with contextlib.suppress(asyncio.CancelledError):
                await self._task
            self._task = None
        while self._pending:
            if not await self.flush():
                break

    async def flush(self) -> bool:
        """Publish up to `MAX_BATCH` pending events; on failure they stay pending. True when sent or nothing
        to send."""
        async with self._lock:
            if not self._pending:
                return True
            chunk = self._pending[:MAX_BATCH]
            try:
                batch = SessionEventBatch(
                    message_id=uuid7(),
                    correlation_id=self._session_id,
                    sent_at=self._clock(),
                    schema_version=1,
                    session_id=self._session_id,
                    tenant_id=self._tenant_id,
                    events=chunk,
                )
            except Exception as exc:  # never wedge the batcher on one bad event: drop this chunk
                log.error("events.batch_invalid", error=type(exc).__name__, count=len(chunk))
                self._remove(chunk)
                self.dropped += len(chunk)
                return False
            for attempt in range(1, PUBLISH_ATTEMPTS + 1):
                try:
                    await self._publish(batch)
                except Exception as exc:
                    log.warning("events.publish_failed", attempt=attempt, error=type(exc).__name__)
                    if attempt < PUBLISH_ATTEMPTS:
                        await asyncio.sleep(RETRY_DELAY_S * attempt)
                    continue
                # By identity: during the retries `record` may have dropped the oldest pending events.
                self._remove(chunk)
                self.published += len(chunk)
                return True
            return False

    def _remove(self, chunk: list[SessionEvent]) -> None:
        sent = {e.event_id for e in chunk}
        self._pending = [e for e in self._pending if e.event_id not in sent]
        if len(self._pending) < MAX_BATCH:
            self._full.clear()

    async def _run(self) -> None:
        while True:
            with contextlib.suppress(TimeoutError):
                await asyncio.wait_for(self._full.wait(), timeout=self._interval_s)
            try:
                await self.flush()
            except Exception as exc:  # keep the timer alive; the events stay pending for the next tick
                log.error("events.flush_crashed", error=type(exc).__name__)
