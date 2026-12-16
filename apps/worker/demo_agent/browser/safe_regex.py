"""Forbidden-rule `name_regex` evaluation with a time limit (B-007, ADR 0040).

Patterns come from tenants' product maps, so they are untrusted. Core.Api refuses known catastrophic shapes
at import; here every search runs on the `regex` engine with `timeout=`, and anything that is not a clean
answer fails closed: a pattern that does not compile or that times out counts as a match, so its rule blocks.
A pattern that timed out once is remembered and not run again, so one bad rule costs one timeout per worker
process (one session, hard rule 6), not one per element of every observation.
"""

from __future__ import annotations

from functools import lru_cache

import regex
import structlog

REGEX_TIMEOUT_S = 0.05
_CACHE_SIZE = 256

log = structlog.get_logger(__name__)

_timed_out: set[str] = set()


@lru_cache(maxsize=_CACHE_SIZE)
def compile_rule_regex(pattern: str) -> regex.Pattern[str] | None:
    """The compiled pattern (re-compatible VERSION0 syntax), or None when it does not compile."""
    try:
        return regex.compile(pattern)
    except (regex.error, ValueError, TypeError, OverflowError, RecursionError):
        return None


def rule_regex_search(pattern: str, text: str, rule_id: str, timeout_s: float = REGEX_TIMEOUT_S) -> bool:
    """True when `pattern` matches in `text`, or when that cannot be decided in time (fail closed)."""
    if pattern in _timed_out:
        return True
    compiled = compile_rule_regex(pattern)
    if compiled is None:
        log.warning("guardrail.regex_invalid", rule_id=rule_id)
        return True
    try:
        return compiled.search(text, timeout=timeout_s) is not None
    except TimeoutError:
        _timed_out.add(pattern)
        log.warning("guardrail.regex_timeout", rule_id=rule_id, timeout_ms=round(timeout_s * 1000))
        return True
    except Exception as exc:  # any engine failure must block, never crash or bypass the guard
        log.warning("guardrail.regex_failed", rule_id=rule_id, reason=type(exc).__name__)
        return True


def reset_for_tests() -> None:
    _timed_out.clear()
    compile_rule_regex.cache_clear()
