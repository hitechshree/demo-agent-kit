"""Worker entry point.

Phase 0 stub: keeps the heartbeat file fresh so compose reports the container healthy. Task 1.5 replaces
this with the real lifecycle (connect to RabbitMQ, register in Redis, wait for AssignSession, serve one
session, exit).
"""

from __future__ import annotations

import asyncio

from demo_agent.health import HEARTBEAT_FILE

HEARTBEAT_INTERVAL_S = 5.0


async def heartbeat_forever(
    interval_s: float = HEARTBEAT_INTERVAL_S, *, iterations: int | None = None
) -> None:
    """Touch the heartbeat file every ``interval_s`` seconds (``iterations`` bounds the loop for tests)."""
    count = 0
    while iterations is None or count < iterations:
        await asyncio.to_thread(HEARTBEAT_FILE.touch)
        count += 1
        await asyncio.sleep(interval_s)


def main() -> None:
    asyncio.run(heartbeat_forever())


if __name__ == "__main__":
    main()
