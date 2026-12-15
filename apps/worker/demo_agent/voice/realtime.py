"""Pipeline B: realtime speech-to-speech (one model hears and speaks).

Every realtime model on the market is a paid cloud API, so this keyless build only checks that a key is
present and refuses otherwise (constraint C2). The cascaded pipeline is the default (ADR 0002).
"""

from __future__ import annotations


class RealtimeUnavailableError(RuntimeError):
    """Raised when VOICE_PIPELINE=realtime but no realtime provider key is configured."""


REALTIME_PROVIDERS = ("openai", "google")


def require_realtime_key(provider: str, api_key: str) -> None:
    if provider not in REALTIME_PROVIDERS:
        raise RealtimeUnavailableError(f"unknown realtime provider {provider!r}")
    if not api_key:
        raise RealtimeUnavailableError(
            f"VOICE_PIPELINE=realtime needs a {provider} key in .env; no key is present (keyless mode)"
        )
    raise RealtimeUnavailableError("realtime adapters are not built yet (HUMAN-TODO: re-run with keys)")
