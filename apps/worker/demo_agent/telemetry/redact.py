"""Hard rule 12: masks for emails, phone numbers and secrets in anything logged or sent as an event."""

from __future__ import annotations

import re
from collections.abc import Mapping
from typing import Any

EMAIL = re.compile(r"\b([A-Za-z0-9._%+-])[A-Za-z0-9._%+-]*@([A-Za-z0-9.-]+\.[A-Za-z]{2,})\b")
# Phone numbers: 7+ digits after a leading +, or 10+ digits, with spaces, dots, dashes or brackets between.
# Dates, times, amounts and short ids are left alone.
PHONE = re.compile(r"(?<![\w])(?:\+\d(?:[\s().-]*\d){6,}|\d(?:[\s().-]*\d){9,})(?![\w])")
ISO_DATE = re.compile(r"\d{4}-\d{2}-\d{2}")
# Whole key names (or their last `_`/`-` part): `access_token` and `password` match, `input_tokens` and
# `bypass` do not.
SECRET_KEYS = re.compile(
    r"(?i)^(?:.*[_-])?(?:pass(?:word|wd|code)?|secret|token|api[_-]?key|apikey|authorization|cookies?|set[_-]cookie"
    r"|credentials?|meeting[_-]url)$"
)
JWT = re.compile(r"\beyJ[\w-]+\.[\w-]+\.[\w-]*")
BEARER = re.compile(r"(?i)\b(bearer|basic)\s+[\w.~+/=-]+")
SECRET_QUERY = re.compile(
    r"(?i)([?&#](?:token|access_token|id_token|code|key|api_key|secret|password|auth|sig|signature|pwd)=)[^&#\s]+"
)
MAX_DEPTH = 8


def mask_email(text: str) -> str:
    """`jane.doe@acme.com` -> `j***@acme.com`."""
    return EMAIL.sub(lambda m: f"{m.group(1)}***@{m.group(2)}", text)


def mask_phone(text: str) -> str:
    """Every digit but the last two becomes `*`; separators are kept."""

    def _mask(match: re.Match[str]) -> str:
        raw = match.group(0)
        if ISO_DATE.search(raw):
            return raw
        digits = sum(c.isdigit() for c in raw)
        seen = 0
        out = []
        for c in raw:
            if c.isdigit():
                seen += 1
                out.append(c if seen > digits - 2 else "*")
            else:
                out.append(c)
        return "".join(out)

    return PHONE.sub(_mask, text)


def mask_secrets(text: str) -> str:
    """JWTs, `Bearer ...` values and secret-looking URL query parameters."""
    text = JWT.sub("[redacted-jwt]", text)
    text = BEARER.sub(lambda m: f"{m.group(1)} [redacted]", text)
    return SECRET_QUERY.sub(lambda m: f"{m.group(1)}[redacted]", text)


def redact_text(text: str) -> str:
    return mask_phone(mask_email(mask_secrets(text)))


def redact(value: Any, depth: int = 0) -> Any:
    """Redacted copy of a JSON-like value: strings masked, secret-named keys replaced, nesting bounded."""
    if depth > MAX_DEPTH:
        return "[truncated]"
    if isinstance(value, str):
        return redact_text(value)
    if isinstance(value, Mapping):
        return {
            str(k): "[redacted]" if SECRET_KEYS.search(str(k)) else redact(v, depth + 1)
            for k, v in value.items()
        }
    if isinstance(value, list | tuple):
        return [redact(v, depth + 1) for v in value]
    return value
