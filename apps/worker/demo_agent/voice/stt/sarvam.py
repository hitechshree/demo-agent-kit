"""Sarvam AI speech-to-text, Saaras v4 (ADR 0036). 23 languages incl. English and Indian languages.

Two engines behind the existing `SttEngine` interface (synchronous; `LocalSTT` runs them in a worker thread):
- `SarvamSttEngine` (default, `SARVAM_STT_MODE=rest`): `POST /speech-to-text`, one VAD segment per request
  (WAV, max 30 s; longer audio is sent in 30 s pieces).
- `SarvamRealtimeSttEngine` (`SARVAM_STT_MODE=realtime`): adds `open_stream`, so `LocalSTT` streams over the
  realtime WebSocket.

ASSUMPTION (unverified: the API reference could not be read while this was built, so every field below must
be checked against docs.sarvam.ai before relying on it; the fakes in the tests encode these same guesses):
- REST: multipart `file` (audio/wav) + form fields `model`, `language_code` (`unknown` = auto-detect);
  response JSON `transcript`, `language_code`.
- WebSocket: `wss://api.sarvam.ai/speech-to-text-realtime/ws?model=...&language-code=...&sample_rate=16000`,
  header `api-subscription-key`; client sends `{"audio": {"data": <base64 PCM16>, "encoding": "audio/wav",
  "sample_rate": 16000}}` and `{"type": "flush"}`; server sends `{"type": "data", "data": {"transcript",
  "language_code"}}` per recognised segment (other message types are ignored).
The transcript text is never logged (it can contain personal data); the key never appears in errors.
"""

from __future__ import annotations

import base64
import json
import time
from collections.abc import Callable
from typing import Any, Protocol
from urllib.parse import urlencode

import httpx

from demo_agent.providers.sarvam import (
    SARVAM_BASE_URL,
    SarvamError,
    auth_headers,
    error_for,
    from_sarvam_language,
    pcm16_to_wav,
    to_sarvam_language,
)
from demo_agent.voice.stt.base import STT_SAMPLE_RATE, Transcript

STT_MODEL = "saaras:v4"
STT_URL = f"{SARVAM_BASE_URL}/speech-to-text"
STT_WS_URL = "wss://api.sarvam.ai/speech-to-text-realtime/ws"
REST_TIMEOUT_S = 30.0
MAX_REST_SECONDS = 30
MAX_REST_BYTES = MAX_REST_SECONDS * STT_SAMPLE_RATE * 2
FLUSH_WAIT_S = 1.5  # after a flush, how long to wait for the last segment's transcript


class WsConnection(Protocol):
    """The part of `websockets.sync.client.ClientConnection` the realtime stream uses."""

    def send(self, message: str) -> None: ...

    def recv(self, timeout: float | None = None) -> str | bytes: ...

    def close(self) -> None: ...


Connector = Callable[[str, dict[str, str]], WsConnection]


def _websockets_connect(url: str, headers: dict[str, str]) -> WsConnection:
    from websockets.sync.client import connect

    return connect(url, additional_headers=headers, open_timeout=10)


class SarvamSttEngine:
    """REST Saaras: one request per VAD segment."""

    def __init__(
        self, api_key: str, *, model: str = STT_MODEL, url: str = STT_URL, client: httpx.Client | None = None
    ) -> None:
        self.name = f"sarvam/{model}"
        self._model = model
        self._url = url
        self._headers = auth_headers(api_key)
        self._client = client or httpx.Client(timeout=REST_TIMEOUT_S)

    def transcribe(self, pcm16: bytes, language: str | None) -> Transcript:
        started = time.monotonic_ns()
        texts: list[str] = []
        detected = ""
        for start in range(0, max(len(pcm16), 1), MAX_REST_BYTES):
            piece = pcm16[start : start + MAX_REST_BYTES]
            if not piece:
                break
            text, lang = self._request(piece, language)
            if text:
                texts.append(text)
            detected = detected or lang
        return Transcript(
            text=" ".join(texts).strip(),
            language=detected or (language or ""),
            duration_ms=(time.monotonic_ns() - started) // 1_000_000,
        )

    def _request(self, pcm16: bytes, language: str | None) -> tuple[str, str]:
        files = {"file": ("audio.wav", pcm16_to_wav(pcm16, STT_SAMPLE_RATE), "audio/wav")}
        data = {"model": self._model, "language_code": to_sarvam_language(language)}
        try:
            resp = self._client.post(self._url, headers=self._headers, files=files, data=data)
            resp.raise_for_status()
            body: Any = resp.json()
        except (httpx.HTTPError, ValueError) as exc:
            raise error_for("speech-to-text", exc) from None
        if not isinstance(body, dict):
            raise SarvamError("sarvam speech-to-text returned an unexpected body", retryable=False)
        return str(body.get("transcript") or "").strip(), from_sarvam_language(body.get("language_code"))


class SarvamRealtimeSttEngine(SarvamSttEngine):
    """Streaming Saaras over the realtime WebSocket; `transcribe` (REST) stays available."""

    def __init__(
        self,
        api_key: str,
        *,
        model: str = STT_MODEL,
        url: str = STT_URL,
        ws_url: str = STT_WS_URL,
        client: httpx.Client | None = None,
        connect: Connector = _websockets_connect,
    ) -> None:
        super().__init__(api_key, model=model, url=url, client=client)
        self._ws_url = ws_url
        self._connect = connect

    def open_stream(self, language: str | None) -> SarvamRealtimeStream:
        query = urlencode(
            {
                "model": self._model,
                "language-code": to_sarvam_language(language),
                "sample_rate": STT_SAMPLE_RATE,
            }
        )
        try:
            conn = self._connect(f"{self._ws_url}?{query}", dict(self._headers))
        except Exception as exc:  # websockets raises several unrelated types; none may carry the key
            raise SarvamError(f"sarvam realtime connect failed: {type(exc).__name__}") from None
        return SarvamRealtimeStream(conn, language)


class SarvamRealtimeStream:
    """One WebSocket per stream. Sarvam returns a transcript per segment it closes; `accept` returns the
    segments received so far in the current utterance, `finish` flushes and returns the utterance."""

    def __init__(self, conn: WsConnection, language: str | None, flush_wait_s: float = FLUSH_WAIT_S) -> None:
        self._conn = conn
        self._language = language or ""
        self._detected = ""
        self._segments: list[str] = []
        self._flush_wait_s = flush_wait_s

    def accept(self, pcm16: bytes) -> str:
        payload = {
            "audio": {
                "data": base64.b64encode(pcm16).decode("ascii"),
                "encoding": "audio/wav",
                "sample_rate": STT_SAMPLE_RATE,
            }
        }
        self._send(payload)
        while self._receive(timeout=0) is not None:
            pass
        return " ".join(self._segments)

    def finish(self) -> Transcript:
        started = time.monotonic_ns()
        self._send({"type": "flush"})
        deadline = time.monotonic() + self._flush_wait_s
        while (left := deadline - time.monotonic()) > 0:
            if self._receive(timeout=left) in (None, "data"):
                break  # the flushed segment's transcript arrived, or nothing more is coming
        while self._receive(timeout=0) is not None:
            pass
        text = " ".join(self._segments).strip()
        language = self._detected or self._language
        self._segments, self._detected = [], ""
        return Transcript(
            text=text, language=language, duration_ms=(time.monotonic_ns() - started) // 1_000_000
        )

    def close(self) -> None:
        self._conn.close()

    def _send(self, payload: dict[str, Any]) -> None:
        try:
            self._conn.send(json.dumps(payload))
        except Exception as exc:  # connection closed or broken
            raise SarvamError(f"sarvam realtime send failed: {type(exc).__name__}") from None

    def _receive(self, timeout: float) -> str | None:
        """Reads one message if one arrives within `timeout`: None = nothing arrived, `data` = a transcript
        message, `other` = any other message (events, unparsable)."""
        try:
            raw = self._conn.recv(timeout=timeout)
        except TimeoutError:
            return None
        except Exception as exc:
            raise SarvamError(f"sarvam realtime receive failed: {type(exc).__name__}") from None
        try:
            message = json.loads(raw)
        except (json.JSONDecodeError, UnicodeDecodeError):
            return "other"
        if not isinstance(message, dict):
            return "other"
        if message.get("type") == "error":
            raise SarvamError("sarvam realtime returned an error message", retryable=False)
        data = message.get("data")
        if message.get("type") != "data" or not isinstance(data, dict):
            return "other"
        if text := str(data.get("transcript") or "").strip():
            self._segments.append(text)
        self._detected = from_sarvam_language(data.get("language_code")) or self._detected
        return "data"


def build_sarvam_stt(api_key: str, mode: str = "rest", base_url: str = SARVAM_BASE_URL) -> SarvamSttEngine:
    """`mode` = `SARVAM_STT_MODE`: `rest` (default) or `realtime`. `base_url` = `SARVAM_BASE_URL`."""
    base = base_url.rstrip("/")
    url = f"{base}/speech-to-text"
    if mode == "realtime":
        ws_base = "wss://" + base.removeprefix("https://") if base.startswith("https://") else base
        return SarvamRealtimeSttEngine(api_key, url=url, ws_url=f"{ws_base}/speech-to-text-realtime/ws")
    if mode == "rest":
        return SarvamSttEngine(api_key, url=url)
    raise SarvamError(f"unknown SARVAM_STT_MODE {mode!r}", retryable=False)
