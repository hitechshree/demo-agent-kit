"""Shared pieces of the Sarvam AI adapters (ADR 0036): auth header, language codes, error mapping, audio.

The key is read only from `SARVAM_API_KEY` (environment or `.env`) and is never logged or put in an error
message (hard rule 12). Error messages carry the HTTP status, never the response body.
"""

from __future__ import annotations

import io
import wave

import httpx

from demo_agent.voice.language import base_language

SARVAM_BASE_URL = "https://api.sarvam.ai"
AUTH_HEADER = "api-subscription-key"
AUTO_DETECT = "unknown"  # Sarvam's language_code for "detect the language"
RETRYABLE_STATUS = frozenset({408, 409, 425, 429})
# Sarvam codes are BCP-47 `<lang>-IN`; Odia is `od-IN` (ISO 639-1 would be `or`).
_SARVAM_LANG = {"or": "od", "od": "od"}


class SarvamError(RuntimeError):
    """A Sarvam request failed. `retryable`: the same request may succeed later (timeouts, 429, 5xx)."""

    def __init__(self, message: str, *, retryable: bool = True, status: int | None = None) -> None:
        super().__init__(message)
        self.retryable = retryable
        self.status = status


class SarvamQuotaError(SarvamError):
    """HTTP 402: the account's credits are exhausted. Not retryable: a human must top it up."""

    def __init__(self, what: str) -> None:
        super().__init__(
            f"sarvam {what}: payment required (HTTP 402), account credits are exhausted; top up the account",
            retryable=False,
            status=402,
        )


def auth_headers(api_key: str) -> dict[str, str]:
    if not api_key:
        raise SarvamError("SARVAM_API_KEY is not set", retryable=False)
    return {AUTH_HEADER: api_key}


def error_for(what: str, exc: Exception) -> SarvamError:
    """402 -> quota error; 429, 408 and 5xx -> retryable; other 4xx -> not retryable; transport -> retryable."""
    if isinstance(exc, httpx.HTTPStatusError):
        status = exc.response.status_code
        if status == 402:
            return SarvamQuotaError(what)
        retryable = status >= 500 or status in RETRYABLE_STATUS
        return SarvamError(f"sarvam {what} failed: HTTP {status}", retryable=retryable, status=status)
    return SarvamError(f"sarvam {what} failed: {type(exc).__name__}")


def to_sarvam_language(language: str | None) -> str:
    """`hi` -> `hi-IN`, `or` -> `od-IN`, None/empty -> `unknown` (auto-detect)."""
    base = base_language(language)
    if not base:
        return AUTO_DETECT
    return f"{_SARVAM_LANG.get(base, base)}-IN"


def from_sarvam_language(code: str | None) -> str:
    """`hi-IN` -> `hi`, `od-IN` -> `or`, unknown/empty -> ``."""
    base = base_language(code)
    if base in ("", AUTO_DETECT):
        return ""
    return "or" if base == "od" else base


def pcm16_to_wav(pcm16: bytes, sample_rate: int) -> bytes:
    buf = io.BytesIO()
    with wave.open(buf, "wb") as out:
        out.setnchannels(1)
        out.setsampwidth(2)
        out.setframerate(sample_rate)
        out.writeframes(pcm16)
    return buf.getvalue()


def wav_to_pcm16(data: bytes) -> tuple[bytes, int]:
    """Mono 16-bit WAV -> (PCM16, sample rate)."""
    try:
        with wave.open(io.BytesIO(data), "rb") as src:
            if src.getsampwidth() != 2 or src.getnchannels() != 1:
                raise SarvamError("sarvam audio is not mono 16-bit", retryable=False)
            return src.readframes(src.getnframes()), src.getframerate()
    except (wave.Error, EOFError) as exc:
        raise SarvamError(f"sarvam audio is not valid WAV: {type(exc).__name__}", retryable=False) from None
