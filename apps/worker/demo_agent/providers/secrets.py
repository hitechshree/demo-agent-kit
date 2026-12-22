"""ISecretStore for the worker. Credentials are read by code only (hard rule 4) and never logged."""

from __future__ import annotations

import asyncio
import json
from dataclasses import dataclass, field
from pathlib import Path
from typing import Protocol


class SecretNotFoundError(KeyError):
    """Raised when a credential reference is missing. The message names the ref, never a value."""


@dataclass(frozen=True, repr=False)
class LoginCredential:
    """Target-app login. `repr` is masked so it can never leak through logs or tracebacks."""

    username: str
    password: str
    totp_secret: str | None = None  # base32 RFC 6238 secret for a one-time-code step (ADR 0041)

    def __repr__(self) -> str:
        return "LoginCredential(username=***, password=***)"


class SecretStore(Protocol):
    async def get_login(self, credential_ref: str) -> LoginCredential: ...


class FileSecretStore:
    """`SECRET_STORE_KIND=file`: JSON vault written by infra/scripts/gen_dev_secrets.py."""

    def __init__(self, path: Path) -> None:
        self._path = path

    async def get_login(self, credential_ref: str) -> LoginCredential:
        raw = await asyncio.to_thread(self._path.read_text, encoding="utf-8")
        entry = json.loads(raw).get(credential_ref)
        if not isinstance(entry, dict) or not {"username", "password"} <= entry.keys():
            raise SecretNotFoundError(f"login credential not found: {credential_ref}")
        totp = entry.get("totp_secret")
        return LoginCredential(
            username=str(entry["username"]),
            password=str(entry["password"]),
            totp_secret=str(totp) if totp else None,
        )


@dataclass
class FakeSecretStore:
    """In-memory store for tests."""

    logins: dict[str, LoginCredential] = field(default_factory=dict)

    async def get_login(self, credential_ref: str) -> LoginCredential:
        try:
            return self.logins[credential_ref]
        except KeyError:
            raise SecretNotFoundError(f"login credential not found: {credential_ref}") from None


DEV_ENVIRONMENTS = frozenset({"local", "dev", "test"})


def build_secret_store(kind: str, path: Path, environment: str) -> SecretStore:
    """The adapter selected by `SECRET_STORE_KIND` (07-infra-config.md section 2).

    Only `file` exists in this build; vault kinds (`azure_kv`, `aws_sm`) fail loudly instead of falling back,
    and the plaintext file store is refused outside local, dev and test (as the control plane does).
    """
    if kind != "file":
        raise RuntimeError(f"secret store {kind!r} is not available in this build")
    if environment not in DEV_ENVIRONMENTS:
        raise RuntimeError("the plaintext file secret store is for local, dev and test only")
    return FileSecretStore(path)
