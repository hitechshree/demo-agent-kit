"""Sarvam AI text-to-speech, Bulbul v4 Flash (ADR 0036), behind the existing `TtsEngine` interface.

Bulbul speaks 11 languages (`BULBUL_LANGUAGES`). Any other language goes to a fallback engine (the factory
passes local Piper, built lazily on first use), resampled to this engine's sample rate because `LocalTTS`
fixes one rate per session. Today's voice languages (en, hi) are both Bulbul languages.

`iter_pcm` reads the HTTP streaming endpoint chunk by chunk (first audio before the clip is complete);
`synthesize` joins it for the sentence-at-a-time `LocalTTS` adapter.

ASSUMPTION (unverified: the API reference could not be read while this was built; check before relying on
it, the fakes in the tests encode these same guesses): `POST /text-to-speech/stream` with JSON `text`,
`target_language_code` (`hi-IN`), `model`, `speech_sample_rate`, `output_audio_codec: "linear16"` and
optional `speaker`, header `api-subscription-key`; the response body is raw mono PCM16 at that rate (a WAV
header, if present, is stripped). Text is never logged; the key never appears in errors.
"""

from __future__ import annotations

import threading
from collections.abc import Callable, Iterator
from typing import Any

import httpx
import numpy as np

from demo_agent.providers.sarvam import SARVAM_BASE_URL, auth_headers, error_for, to_sarvam_language
from demo_agent.voice.language import base_language
from demo_agent.voice.tts.base import Speech, TtsEngine

TTS_MODEL = "bulbul:v4-flash"
TTS_STREAM_URL = f"{SARVAM_BASE_URL}/text-to-speech/stream"
SARVAM_SAMPLE_RATE = 24_000
TTS_TIMEOUT_S = 30.0
MAX_CHARS_PER_REQUEST = 1500  # sentences are far shorter; longer text is split at spaces
WAV_HEADER_BYTES = 44
# Bulbul's 11 languages as base tags (`or` = Odia, Sarvam code `od-IN`).
BULBUL_LANGUAGES = frozenset({"bn", "en", "gu", "hi", "kn", "ml", "mr", "or", "pa", "ta", "te"})


def split_text(text: str, limit: int = MAX_CHARS_PER_REQUEST) -> list[str]:
    parts: list[str] = []
    rest = text.strip()
    while len(rest) > limit:
        cut = rest.rfind(" ", 0, limit)
        cut = cut if cut > 0 else limit
        parts.append(rest[:cut].strip())
        rest = rest[cut:].strip()
    return [*parts, rest] if rest else parts


def resample_pcm16(pcm16: bytes, src_rate: int, dst_rate: int) -> bytes:
    """Linear interpolation; good enough for the rare fallback voice."""
    if src_rate == dst_rate or not pcm16:
        return pcm16
    samples = np.frombuffer(pcm16, dtype=np.int16).astype(np.float32)
    n_out = max(1, round(len(samples) * dst_rate / src_rate))
    positions = np.linspace(0, len(samples) - 1, n_out)
    out = np.interp(positions, np.arange(len(samples)), samples)
    return bytes(np.clip(out, -32768, 32767).astype(np.int16).tobytes())


class SarvamTtsEngine:
    def __init__(
        self,
        api_key: str,
        *,
        model: str = TTS_MODEL,
        speaker: str = "",
        url: str = TTS_STREAM_URL,
        sample_rate: int = SARVAM_SAMPLE_RATE,
        fallback: Callable[[], TtsEngine] | None = None,
        client: httpx.Client | None = None,
    ) -> None:
        self.name = f"sarvam/{model}"
        self.sample_rate = sample_rate
        self._model = model
        self._speaker = speaker
        self._url = url
        self._headers = auth_headers(api_key)
        self._client = client or httpx.Client(timeout=TTS_TIMEOUT_S)
        self._fallback_factory = fallback
        self._fallback: TtsEngine | None = None
        self._lock = threading.Lock()

    def supports(self, language: str) -> bool:
        return base_language(language) in BULBUL_LANGUAGES

    def synthesize(self, text: str, language: str) -> Speech:
        if not self.supports(language):
            return self._synthesize_fallback(text, language)
        return Speech(pcm16=b"".join(self.iter_pcm(text, language)), sample_rate=self.sample_rate)

    def iter_pcm(self, text: str, language: str) -> Iterator[bytes]:
        """PCM16 chunks as they arrive (always an even number of bytes)."""
        for part in split_text(text):
            yield from self._stream_one(part, language)

    def _stream_one(self, text: str, language: str) -> Iterator[bytes]:
        body: dict[str, Any] = {
            "text": text,
            "target_language_code": to_sarvam_language(language),
            "model": self._model,
            "speech_sample_rate": self.sample_rate,
            "output_audio_codec": "linear16",
        }
        if self._speaker:
            body["speaker"] = self._speaker
        pending = b""
        first = True
        try:
            with self._client.stream("POST", self._url, headers=self._headers, json=body) as resp:
                resp.raise_for_status()
                for chunk in resp.iter_bytes():
                    pending += chunk
                    if first:
                        if len(pending) < WAV_HEADER_BYTES and b"RIFF".startswith(pending[:4]):
                            continue  # might be the start of a WAV header: wait for the rest
                        if pending.startswith(b"RIFF"):
                            pending = pending[WAV_HEADER_BYTES:]
                        first = False
                    even = len(pending) - len(pending) % 2
                    if even:
                        yield pending[:even]
                        pending = pending[even:]
        except httpx.HTTPError as exc:
            raise error_for("text-to-speech", exc) from None

    def _synthesize_fallback(self, text: str, language: str) -> Speech:
        if self._fallback_factory is None:
            raise ValueError(f"sarvam TTS does not speak {language!r} and no fallback engine is configured")
        with self._lock:
            if self._fallback is None:
                self._fallback = self._fallback_factory()
            engine = self._fallback
        speech = engine.synthesize(text, language)
        return Speech(
            pcm16=resample_pcm16(speech.pcm16, speech.sample_rate, self.sample_rate),
            sample_rate=self.sample_rate,
        )


def build_sarvam_tts(
    api_key: str,
    *,
    speaker: str = "",
    fallback: Callable[[], TtsEngine] | None = None,
    base_url: str = SARVAM_BASE_URL,
) -> SarvamTtsEngine:
    url = f"{base_url.rstrip('/')}/text-to-speech/stream"
    return SarvamTtsEngine(api_key, speaker=speaker, fallback=fallback, url=url)
