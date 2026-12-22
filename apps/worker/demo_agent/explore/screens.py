"""Where explorer screenshots go (ADR 0043): the object store in explore-worker mode, a folder for the CLI.

Object keys are `tenants/<tenant_id>/explore/<job_id>/screens/<name>.jpg` in the worker's artefact
bucket, the same upload path as session artefacts (`providers.object_store`); the draft map's
`screenshot_ref` is that key. Core.Api keeps only refs under the job's own prefix. A failed upload leaves
the ref empty; it never stops the run.
"""

from __future__ import annotations

import asyncio
import re
from pathlib import Path
from typing import Protocol
from uuid import UUID

import structlog

from demo_agent.providers.object_store import ObjectStore, ObjectStoreError

log = structlog.get_logger(__name__)

_NAME = re.compile(r"^[a-z0-9][a-z0-9_-]{0,63}\.jpg$")
JPEG = "image/jpeg"


class ScreenStore(Protocol):
    async def save(self, name: str, data: bytes) -> str | None: ...


def _check(name: str) -> None:
    if not _NAME.fullmatch(name):
        raise ValueError(f"invalid screenshot name: {name!r}")


def screen_key(tenant_id: UUID, job_id: UUID, name: str) -> str:
    _check(name)
    return f"tenants/{tenant_id}/explore/{job_id}/screens/{name}"


class LocalScreens:
    """CLI runs: `<out_dir>/screens/<name>`, referenced as `screens/<name>` next to the draft."""

    def __init__(self, out_dir: Path) -> None:
        self._dir = out_dir / "screens"

    async def save(self, name: str, data: bytes) -> str | None:
        _check(name)

        def write() -> None:
            self._dir.mkdir(parents=True, exist_ok=True)
            (self._dir / name).write_bytes(data)

        try:
            await asyncio.to_thread(write)
        except OSError as exc:
            log.warning("explore.screenshot_write_failed", reason=type(exc).__name__)
            return None
        return f"screens/{name}"


class ObjectStoreScreens:
    """Explore-worker runs: the object store; the ref is the object key."""

    def __init__(self, store: ObjectStore, tenant_id: UUID, job_id: UUID) -> None:
        self._store = store
        self._tenant_id = tenant_id
        self._job_id = job_id
        self.uploaded = 0
        self.failed = 0

    async def save(self, name: str, data: bytes) -> str | None:
        key = screen_key(self._tenant_id, self._job_id, name)
        try:
            ref = await self._store.put_bytes(key, data, JPEG)
        except (ObjectStoreError, OSError) as exc:
            self.failed += 1
            log.warning(
                "explore.screenshot_upload_failed", job_id=str(self._job_id), reason=type(exc).__name__
            )
            return None
        self.uploaded += 1
        return ref
