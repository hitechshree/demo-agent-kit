"""RabbitMQ for the worker (aio-pika): its own assignment queue, heartbeats, event batches, SessionCompleted.

Topology (ADR 0014, infra/rabbitmq/definitions.json): `worker.<id>` is declared here, exclusive and
auto-delete,
on the default exchange; heartbeats go to exchange `demo.sessions` with routing key `worker.heartbeat`, event
batches with `session.events`, SessionCompleted with `session.completed`. Publishes are confirmed and
persistent. The same queue also carries `RunTestJob` (a login check or playbook test instead of a session,
ADR 0041). Meeting sessions also bind an exclusive auto-delete queue to `meeting.command.<session_id>`
for the control plane's `MeetingCommand` (ADR 0038).
"""

from __future__ import annotations

import asyncio
import contextlib
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field
from typing import Protocol, TypeVar
from uuid import UUID

import aio_pika
import structlog
from aio_pika.abc import AbstractIncomingMessage, AbstractRobustConnection
from pydantic import BaseModel, ValidationError

from demo_agent.contracts.models import (
    AssignExplore,
    AssignSession,
    MeetingCommand,
    RunTestJob,
    SessionCompleted,
    SessionEventBatch,
    WorkerHeartbeat,
)

log = structlog.get_logger(__name__)
PUBLISH_TIMEOUT_S = 5.0

EXCHANGE = "demo.sessions"
HEARTBEAT_KEY = "worker.heartbeat"
EVENTS_KEY = "session.events"
COMPLETED_KEY = "session.completed"
MAX_ASSIGN_BYTES = 64 * 1024
MEETING_COMMAND_KEY = "meeting.command.{session_id}"
MAX_COMMAND_BYTES = 4 * 1024

# What a ready worker can be handed on its own queue: a session, or one short test job (ADR 0041).
WorkerMessage = AssignSession | RunTestJob
T = TypeVar("T", bound=BaseModel)


class Bus(Protocol):
    async def listen_for_assignment(self, worker_id: str) -> asyncio.Queue[WorkerMessage]: ...

    async def stop_listening(self) -> None: ...

    async def publish_heartbeat(self, message: WorkerHeartbeat) -> None: ...

    async def publish_events(self, message: SessionEventBatch) -> None: ...

    async def publish_completed(self, message: SessionCompleted) -> None: ...

    async def close(self) -> None: ...


def parse_assignment(body: bytes) -> AssignSession | None:
    """A valid AssignSession or None (oversized, malformed or wrong shape: rejected, never retried)."""
    if len(body) > MAX_ASSIGN_BYTES:
        return None
    try:
        return AssignSession.model_validate_json(body)
    except ValidationError:
        return None


def parse_worker_message(body: bytes) -> WorkerMessage | None:
    """An AssignSession or a RunTestJob (both forbid extra fields: a body matches one at most), else None."""
    assignment = parse_assignment(body)
    if assignment is not None or len(body) > MAX_ASSIGN_BYTES:
        return assignment
    try:
        return RunTestJob.model_validate_json(body)
    except ValidationError:
        return None


def parse_meeting_command(body: bytes) -> MeetingCommand | None:
    """A valid MeetingCommand or None (oversized or malformed: dropped)."""
    if len(body) > MAX_COMMAND_BYTES:
        return None
    try:
        return MeetingCommand.model_validate_json(body)
    except ValidationError:
        return None


def parse_explore_assignment(body: bytes) -> AssignExplore | None:
    """A valid AssignExplore or None (ADR 0043); same limits as AssignSession."""
    if len(body) > MAX_ASSIGN_BYTES:
        return None
    try:
        return AssignExplore.model_validate_json(body)
    except ValidationError:
        return None


@dataclass
class FakeBus:
    """In-memory bus for tests: `deliver` an assignment, inspect what was published."""

    heartbeats: list[WorkerHeartbeat] = field(default_factory=list)
    batches: list[SessionEventBatch] = field(default_factory=list)
    completed: list[SessionCompleted] = field(default_factory=list)
    fail_publish: bool = False
    listening: str | None = None
    closed: bool = False
    _queue: asyncio.Queue[WorkerMessage] = field(default_factory=asyncio.Queue)

    async def listen_for_assignment(self, worker_id: str) -> asyncio.Queue[WorkerMessage]:
        self.listening = worker_id
        return self._queue

    async def stop_listening(self) -> None:
        self.listening = None

    def deliver(self, message: WorkerMessage) -> None:
        self._queue.put_nowait(message)

    async def _check(self) -> None:
        if self.fail_publish:
            raise ConnectionError("fake broker down")

    async def publish_heartbeat(self, message: WorkerHeartbeat) -> None:
        await self._check()
        self.heartbeats.append(message)

    async def publish_events(self, message: SessionEventBatch) -> None:
        await self._check()
        self.batches.append(message)

    async def publish_completed(self, message: SessionCompleted) -> None:
        await self._check()
        self.completed.append(message)

    async def close(self) -> None:
        self.closed = True


class RabbitBus:  # pragma: no cover - needs a broker; covered by the Docker integration run (HUMAN-TODO 21)
    def __init__(self, url: str) -> None:
        self._url = url
        self._connection: AbstractRobustConnection | None = None
        self._channel: aio_pika.abc.AbstractChannel | None = None
        self._exchange: aio_pika.abc.AbstractExchange | None = None
        self._queue: aio_pika.abc.AbstractQueue | None = None
        self._consumer_tag: str | None = None

    async def connect(self) -> None:
        self._connection = await aio_pika.connect_robust(
            self._url, client_properties={"connection_name": "worker"}
        )
        self._channel = await self._connection.channel(publisher_confirms=True)
        await self._channel.set_qos(prefetch_count=1)
        self._exchange = await self._channel.get_exchange(EXCHANGE, ensure=True)

    async def listen_for_assignment(self, worker_id: str) -> asyncio.Queue[WorkerMessage]:
        return await self._listen(worker_id, parse_worker_message)

    async def listen_for_explore(self, worker_id: str) -> asyncio.Queue[AssignExplore]:
        """MODE=explore: the same own queue `worker.<id>`, carrying one AssignExplore (ADR 0043)."""
        return await self._listen(worker_id, parse_explore_assignment)

    async def _listen(self, worker_id: str, parse: Callable[[bytes], T | None]) -> asyncio.Queue[T]:
        assert self._channel is not None
        inbox: asyncio.Queue[T] = asyncio.Queue()
        self._queue = await self._channel.declare_queue(
            f"worker.{worker_id}", exclusive=True, auto_delete=True
        )

        async def on_message(message: AbstractIncomingMessage) -> None:
            assignment = parse(message.body)
            if assignment is None or not inbox.empty():
                log.warning(
                    "assignment.rejected", reason="invalid" if assignment is None else "already assigned"
                )
                await message.reject(requeue=False)
                return
            await message.ack()
            inbox.put_nowait(assignment)

        self._consumer_tag = await self._queue.consume(on_message)
        return inbox

    async def stop_listening(self) -> None:
        if self._queue is not None and self._consumer_tag is not None:
            with contextlib.suppress(Exception):
                await self._queue.cancel(self._consumer_tag)
            self._consumer_tag = None

    async def listen_for_meeting_commands(
        self, session_id: UUID, handler: Callable[[MeetingCommand], Awaitable[None]]
    ) -> Callable[[], Awaitable[None]]:
        """`MeetingCommand`s for this session; returns the unsubscribe call (session/meeting_runner.py)."""
        assert self._channel is not None and self._exchange is not None
        queue = await self._channel.declare_queue(exclusive=True, auto_delete=True)
        await queue.bind(self._exchange, MEETING_COMMAND_KEY.format(session_id=session_id))

        async def on_message(message: AbstractIncomingMessage) -> None:
            await message.ack()  # commands are only useful now (30 s TTL); never redelivered
            command = parse_meeting_command(message.body)
            if command is None:
                log.warning("meeting.command_rejected", session_id=str(session_id))
                return
            try:
                await handler(command)
            except Exception as exc:
                log.error("meeting.command_failed", session_id=str(session_id), reason=type(exc).__name__)

        tag = await queue.consume(on_message)

        async def unsubscribe() -> None:
            with contextlib.suppress(Exception):
                await queue.cancel(tag)

        return unsubscribe

    async def _publish(self, key: str, message: BaseModel) -> None:
        assert self._exchange is not None
        await self._exchange.publish(
            aio_pika.Message(
                message.model_dump_json(exclude_none=True).encode("utf-8"),
                content_type="application/json",
                delivery_mode=aio_pika.DeliveryMode.PERSISTENT,
            ),
            routing_key=key,
            timeout=PUBLISH_TIMEOUT_S,
        )

    async def publish_heartbeat(self, message: WorkerHeartbeat) -> None:
        await self._publish(HEARTBEAT_KEY, message)

    async def publish_events(self, message: SessionEventBatch) -> None:
        await self._publish(EVENTS_KEY, message)

    async def publish_completed(self, message: SessionCompleted) -> None:
        await self._publish(COMPLETED_KEY, message)

    async def close(self) -> None:
        await self.stop_listening()
        if self._connection is not None:
            await self._connection.close()
