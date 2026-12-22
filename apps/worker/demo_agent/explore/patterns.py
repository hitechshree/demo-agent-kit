"""Page patterns (04-worker.md section 15): URL templating and a structural fingerprint per screen."""

from __future__ import annotations

import hashlib
import re
from collections import Counter
from urllib.parse import urlsplit

from demo_agent.contracts import Observation

ID_SEGMENT = "{id}"
_UUID = re.compile(r"^[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}$", re.IGNORECASE)
_NUMERIC = re.compile(r"^\d+$")
_HEX_HASH = re.compile(r"^[0-9a-f]{12,}$", re.IGNORECASE)
# Opaque ids such as `cus_8f3Kq2Lm9x` or `INV-2024-0042`: a letter prefix plus a long digit/mixed tail.
_PREFIXED_ID = re.compile(r"^[a-z]{1,8}[_-][A-Za-z0-9_-]*\d[A-Za-z0-9_-]{3,}$", re.IGNORECASE)
_MIXED_TOKEN = re.compile(r"^(?=.*\d)(?=.*[a-zA-Z])[A-Za-z0-9]{16,}$")
_KEY_PART = re.compile(r"[^a-z0-9_]+")
FINGERPRINT_ROLES = frozenset(
    {"heading", "tab", "table", "searchbox", "textbox", "combobox", "dialog", "form"}
)


def is_id_segment(segment: str) -> bool:
    return bool(
        _UUID.match(segment)
        or _NUMERIC.match(segment)
        or _HEX_HASH.match(segment)
        or _PREFIXED_ID.match(segment)
        or _MIXED_TOKEN.match(segment)
    )


def url_pattern(url: str) -> str:
    """Path of ``url`` with ids as `{id}`, no query or fragment (`/customers/42` -> `/customers/{id}`)."""
    path = urlsplit(url).path or "/"
    segments = [ID_SEGMENT if is_id_segment(s) else s for s in path.split("/") if s]
    return "/" + "/".join(segments)


def pattern_regex(pattern: str) -> re.Pattern[str]:
    """`{anything}` matches one path segment; trailing slash optional."""
    return re.compile("^" + re.sub(r"\\\{[^}]+\\\}", "[^/]+", re.escape(pattern.rstrip("/") or "/")) + "/?$")


def normalize_pattern(pattern: str) -> str:
    """Any placeholder name becomes `{id}` so map patterns compare with explorer patterns."""
    path = re.sub(r"\{[^}]+\}", ID_SEGMENT, pattern.split("?", 1)[0])
    trimmed = path.rstrip("/")
    return trimmed if trimmed.startswith("/") else "/" + trimmed


def fingerprint(observation: Observation) -> str:
    """Structural fingerprint: role counts plus heading-free layout, independent of the record shown.

    Two customer pages with different names share a fingerprint; a list page and a form page do not.
    """
    roles = Counter(e.role for e in observation.elements if e.role in FINGERPRINT_ROLES)
    shape = ";".join(f"{role}:{min(count, 9)}" for role, count in sorted(roles.items()))
    tables = ";".join("|".join(e.headers or ()) for e in observation.elements if e.role == "table")
    digest = hashlib.sha256(f"{shape}#{tables}#{len(observation.dialogs)}".encode()).hexdigest()
    return digest[:16]


def propose_page_key(pattern: str) -> str:
    """Deterministic page key for a pattern (`/customers/{id}` -> `customers.detail`, `/` -> `home`)."""
    parts = [p for p in pattern.strip("/").split("/") if p]
    if not parts:
        return "home"
    out: list[str] = []
    for part in parts:
        if part == ID_SEGMENT:
            out.append("detail")
            continue
        cleaned = _KEY_PART.sub("_", part.lower()).strip("_") or "page"
        out.append(cleaned[:40])
    return ".".join(out)


def sanitize_page_key(key: str) -> str | None:
    """A proposed key in the import format's shape (`^[a-z0-9_]+(\\.[a-z0-9_]+)*$`), or None."""
    parts = [_KEY_PART.sub("_", p.lower()).strip("_") for p in key.strip().split(".")]
    parts = [p for p in parts if p]
    if not parts:
        return None
    result = ".".join(parts)[:120].rstrip(".")
    return result or None
