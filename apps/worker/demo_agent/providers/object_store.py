"""IObjectStore for the worker: session artefacts under `tenants/<tenant_id>/sessions/<session_id>/` (ADR
0014).

`MinioObjectStore` (MinIO, S3-compatible) when OBJECT_STORE_ENDPOINT is set; `FileObjectStore`
(OBJECT_STORE_PATH) for
local runs and tests; `FakeObjectStore` in memory. A returned ref is the object key, never a URL with
credentials.
"""

from __future__ import annotations

import asyncio
import io
import re
import shutil
from dataclasses import dataclass, field
from pathlib import Path
from typing import Protocol
from urllib.parse import urlsplit
from uuid import UUID

SESSIONS_BUCKET = "sessions"
_NAME = re.compile(r"^[a-z0-9][a-z0-9._-]{0,63}$")


class ObjectStoreError(RuntimeError):
    """Upload failed. The message never contains credentials."""


def artefact_key(tenant_id: UUID, session_id: UUID, name: str) -> str:
    if not _NAME.fullmatch(name):
        raise ValueError(f"invalid artefact name: {name!r}")
    return f"tenants/{tenant_id}/sessions/{session_id}/{name}"


class ObjectStore(Protocol):
    async def put_bytes(self, key: str, data: bytes, content_type: str) -> str: ...

    async def put_file(self, key: str, path: Path, content_type: str) -> str: ...


@dataclass
class FakeObjectStore:
    objects: dict[str, tuple[bytes, str]] = field(default_factory=dict)
    fail: bool = False

    async def put_bytes(self, key: str, data: bytes, content_type: str) -> str:
        if self.fail:
            raise ObjectStoreError("fake store failure")
        self.objects[key] = (data, content_type)
        return key

    async def put_file(self, key: str, path: Path, content_type: str) -> str:
        return await self.put_bytes(key, await asyncio.to_thread(path.read_bytes), content_type)


class FileObjectStore:
    """Writes `<root>/<bucket>/<key>`; keys are checked so nothing lands outside the root."""

    def __init__(self, root: Path, bucket: str = SESSIONS_BUCKET) -> None:
        self._root = (root / bucket).resolve()

    def _path(self, key: str) -> Path:
        target = (self._root / key).resolve()
        if not target.is_relative_to(self._root) or ".." in Path(key).parts:
            raise ObjectStoreError("object key escapes the store root")
        return target

    async def put_bytes(self, key: str, data: bytes, content_type: str) -> str:
        target = self._path(key)

        def write() -> None:
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)

        await asyncio.to_thread(write)
        return key

    async def put_file(self, key: str, path: Path, content_type: str) -> str:
        target = self._path(key)

        def copy() -> None:
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(path, target)

        try:
            await asyncio.to_thread(copy)
        except OSError as exc:
            raise ObjectStoreError(f"write failed: {type(exc).__name__}") from None
        return key


class MinioObjectStore:
    """MinIO / S3 through the `minio` client, run in a thread (the client is blocking)."""

    def __init__(
        self, endpoint: str, access_key: str, secret_key: str, bucket: str = SESSIONS_BUCKET
    ) -> None:
        from minio import Minio  # imported here so tests without MinIO never load it

        parts = urlsplit(endpoint if "://" in endpoint else f"http://{endpoint}")
        if not parts.netloc:
            raise ValueError("OBJECT_STORE_ENDPOINT has no host")
        self._client = Minio(
            parts.netloc, access_key=access_key, secret_key=secret_key, secure=parts.scheme == "https"
        )
        self._bucket = bucket

    async def put_bytes(self, key: str, data: bytes, content_type: str) -> str:
        try:
            await asyncio.to_thread(
                self._client.put_object,
                self._bucket,
                key,
                io.BytesIO(data),
                len(data),
                content_type=content_type,
            )
        except Exception as exc:
            raise ObjectStoreError(f"upload failed: {type(exc).__name__}") from None
        return key

    async def put_file(self, key: str, path: Path, content_type: str) -> str:
        try:
            await asyncio.to_thread(
                self._client.fput_object, self._bucket, key, str(path), content_type=content_type
            )
        except Exception as exc:
            raise ObjectStoreError(f"upload failed: {type(exc).__name__}") from None
        return key
