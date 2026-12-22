"""Ready-pool registration in Redis (04-worker.md section 1, ADR 0014).

Ready: SET `worker:<id>` (TTL 15 s) BEFORE SADD `workers:ready:<region>`, both on every heartbeat, so the
Orchestrator never pops a worker whose heartbeat key is missing. Busy: refresh the key only. On assignment
and on
exit: SREM (the Orchestrator's SPOP normally removed it already).
"""

from __future__ import annotations

import re
import secrets
from collections.abc import Awaitable
from typing import Any, Protocol

WORKER_ID = re.compile(r"^[a-z0-9][a-z0-9-]{0,63}$")


class RedisLike(Protocol):
    def set(self, name: Any, value: Any, *args: Any, **kwargs: Any) -> Awaitable[Any]: ...

    def sadd(self, name: Any, *values: Any) -> Awaitable[Any]: ...

    def srem(self, name: Any, *values: Any) -> Awaitable[Any]: ...

    def delete(self, *names: Any) -> Awaitable[Any]: ...


def new_worker_id(prefix: str = "w") -> str:
    """Fresh per process (ADR 0014): a restarted container never reuses an id."""
    worker_id = f"{prefix}-{secrets.token_hex(8)}"
    if not WORKER_ID.fullmatch(worker_id):
        raise ValueError("worker id prefix must be lowercase letters, digits and dashes")
    return worker_id


SESSION_POOL = "ready"
EXPLORE_POOL = "explore"  # MODE=explore workers: `workers:explore:<region>` (ADR 0043)


class WorkerRegistry:
    def __init__(
        self, redis: RedisLike, worker_id: str, region: str, ttl_s: int = 15, pool: str = SESSION_POOL
    ) -> None:
        if not WORKER_ID.fullmatch(worker_id):
            raise ValueError("invalid worker id")
        if pool not in (SESSION_POOL, EXPLORE_POOL):
            raise ValueError("unknown worker pool")
        self._redis = redis
        self.worker_id = worker_id
        self.region = region
        self.pool = pool
        self._ttl_s = ttl_s

    @property
    def heartbeat_key(self) -> str:
        return f"worker:{self.worker_id}"

    @property
    def ready_key(self) -> str:
        return f"workers:{self.pool}:{self.region}"

    async def mark_ready(self) -> None:
        await self._redis.set(self.heartbeat_key, "ready", ex=self._ttl_s)
        await self._redis.sadd(self.ready_key, self.worker_id)

    async def refresh_ready(self) -> None:
        """Heartbeat while ready: refresh `worker:<id>`. Re-add to the pool only if the key had expired or
        Redis lost it; after an Orchestrator SPOP the key still exists, so the worker is not offered twice."""
        previous = await self._redis.set(self.heartbeat_key, "ready", ex=self._ttl_s, get=True)
        if previous is None:
            await self._redis.sadd(self.ready_key, self.worker_id)

    async def mark_busy(self, session_id: str) -> None:
        await self._redis.set(self.heartbeat_key, f"busy:{session_id}", ex=self._ttl_s)

    async def leave_pool(self) -> None:
        await self._redis.srem(self.ready_key, self.worker_id)

    async def remove(self) -> None:
        await self.leave_pool()
        await self._redis.delete(self.heartbeat_key)
