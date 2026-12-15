"""Login storage-state cache in Redis (04-worker.md section 3), encrypted with WORKER_STATE_KEY.

Key `storage:<app_id>:<credential_version>`, TTL 6 h. The credential version is an HMAC of the credential, so
a
rotated password starts a fresh cache and the credential itself is never stored. AES-256-GCM with the Redis
key as
associated data: an entry copied under another app's key does not decrypt.
"""

from __future__ import annotations

import hashlib
import hmac
import json
import os
from collections.abc import Awaitable
from typing import Any, Protocol
from uuid import UUID

import structlog
from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF

from demo_agent.providers.secrets import LoginCredential

log = structlog.get_logger(__name__)

TTL_S = 6 * 3600
NONCE_BYTES = 12
MIN_KEY_CHARS = 32
MAX_STATE_BYTES = 2 * 1024 * 1024


class KeyValueStore(Protocol):
    def get(self, name: Any) -> Awaitable[Any]: ...

    def set(self, name: Any, value: Any, ex: Any = None) -> Awaitable[Any]: ...

    def delete(self, *names: Any) -> Awaitable[Any]: ...


class StateCipher:
    def __init__(self, secret: str) -> None:
        if len(secret) < MIN_KEY_CHARS:
            raise ValueError(f"WORKER_STATE_KEY must be at least {MIN_KEY_CHARS} characters")
        material = secret.encode("utf-8")
        self._aead = AESGCM(
            HKDF(algorithm=hashes.SHA256(), length=32, salt=None, info=b"demoagent storage-state v1").derive(
                material
            )
        )
        self._mac_key = HKDF(
            algorithm=hashes.SHA256(), length=32, salt=None, info=b"demoagent credential-version v1"
        ).derive(material)

    def credential_version(self, credential_ref: str, credential: LoginCredential) -> str:
        message = "\x00".join((credential_ref, credential.username, credential.password)).encode("utf-8")
        return hmac.new(self._mac_key, message, hashlib.sha256).hexdigest()[:24]

    def seal(self, plaintext: bytes, aad: bytes) -> bytes:
        nonce = os.urandom(NONCE_BYTES)
        return nonce + self._aead.encrypt(nonce, plaintext, aad)

    def open(self, sealed: bytes, aad: bytes) -> bytes:
        return self._aead.decrypt(sealed[:NONCE_BYTES], sealed[NONCE_BYTES:], aad)


class StorageStateCache:
    def __init__(self, store: KeyValueStore, cipher: StateCipher) -> None:
        self._store = store
        self._cipher = cipher

    @staticmethod
    def key(app_id: UUID, version: str) -> str:
        return f"storage:{app_id}:{version}"

    async def load(self, app_id: UUID, version: str) -> dict[str, Any] | None:
        key = self.key(app_id, version)
        try:
            sealed = await self._store.get(key)
            if sealed is None:
                return None
            if isinstance(sealed, str):
                sealed = sealed.encode("latin-1")
            state = json.loads(self._cipher.open(sealed, key.encode()))
        except (InvalidTag, ValueError, TypeError) as exc:
            log.warning("storage_state.unreadable", reason=type(exc).__name__)
            await self.forget(app_id, version)
            return None
        except Exception as exc:  # cache only: a Redis error means a fresh login, never a failed session
            log.warning("storage_state.load_failed", reason=type(exc).__name__)
            return None
        return state if isinstance(state, dict) else None

    async def save(self, app_id: UUID, version: str, state: dict[str, Any]) -> bool:
        key = self.key(app_id, version)
        raw = json.dumps(state, separators=(",", ":")).encode("utf-8")
        if len(raw) > MAX_STATE_BYTES:
            log.warning("storage_state.too_large", size=len(raw))
            return False
        try:
            await self._store.set(key, self._cipher.seal(raw, key.encode()), ex=TTL_S)
        except Exception as exc:
            log.warning("storage_state.save_failed", reason=type(exc).__name__)
            return False
        return True

    async def forget(self, app_id: UUID, version: str) -> None:
        try:
            await self._store.delete(self.key(app_id, version))
        except Exception as exc:
            log.warning("storage_state.delete_failed", reason=type(exc).__name__)
