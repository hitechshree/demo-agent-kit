"""ADR 0036: Sarvam STT (REST + realtime) and TTS adapters, shared helpers and factory registration.

All responses here are SYNTHETIC: they encode the request/response shapes assumed in ADR 0036 and were not
recorded from Sarvam's API (no key exists). Live checks: tests/live/test_sarvam_live.py.
"""

from __future__ import annotations

import base64
import json
from collections import deque
from pathlib import Path
from typing import Any

import httpx
import numpy as np
import pytest
from pydantic import SecretStr

from demo_agent.config import WorkerSettings
from demo_agent.providers.sarvam import (
    SarvamError,
    SarvamQuotaError,
    auth_headers,
    error_for,
    from_sarvam_language,
    pcm16_to_wav,
    to_sarvam_language,
    wav_to_pcm16,
)
from demo_agent.voice import sarvam_factory
from demo_agent.voice.pipeline import VoiceConfig, build_stt_engine, build_tts_engine, stt_language
from demo_agent.voice.stt.base import STT_SAMPLE_RATE
from demo_agent.voice.stt.sarvam import (
    MAX_REST_BYTES,
    SarvamRealtimeStream,
    SarvamRealtimeSttEngine,
    SarvamSttEngine,
    build_sarvam_stt,
)
from demo_agent.voice.tts.base import Speech
from demo_agent.voice.tts.fake import FakeTtsEngine
from demo_agent.voice.tts.sarvam import SarvamTtsEngine, build_sarvam_tts, resample_pcm16, split_text

KEY = "test-sarvam-key"


def client(handler: Any) -> httpx.Client:
    return httpx.Client(transport=httpx.MockTransport(handler))


def settings(**changes: Any) -> WorkerSettings:
    base: dict[str, Any] = {"_env_file": None}
    return WorkerSettings(**base, **changes)


# ---------- shared helpers ----------


def test_language_codes_round_trip() -> None:
    assert to_sarvam_language("hi") == "hi-IN" and to_sarvam_language("en-US") == "en-IN"
    assert to_sarvam_language("or") == "od-IN" and to_sarvam_language(None) == "unknown"
    assert from_sarvam_language("hi-IN") == "hi" and from_sarvam_language("od-IN") == "or"
    assert from_sarvam_language("unknown") == "" and from_sarvam_language(None) == ""


def test_wav_round_trip_and_errors() -> None:
    pcm = np.arange(100, dtype=np.int16).tobytes()
    assert wav_to_pcm16(pcm16_to_wav(pcm, 16000)) == (pcm, 16000)
    with pytest.raises(SarvamError, match="WAV"):
        wav_to_pcm16(b"not a wav")


def test_auth_and_error_mapping() -> None:
    assert auth_headers("k") == {"api-subscription-key": "k"}
    with pytest.raises(SarvamError, match="SARVAM_API_KEY"):
        auth_headers("")
    req = httpx.Request("POST", "https://api.sarvam.ai/x")

    def status_error(code: int) -> httpx.HTTPStatusError:
        return httpx.HTTPStatusError("e", request=req, response=httpx.Response(code, request=req))

    assert isinstance(error_for("tts", status_error(402)), SarvamQuotaError)
    assert error_for("tts", status_error(429)).retryable and error_for("tts", status_error(502)).retryable
    assert not error_for("tts", status_error(400)).retryable
    assert error_for("tts", httpx.ReadTimeout("t")).retryable


# ---------- STT REST ----------


def stt_handler(calls: list[httpx.Request], transcript: str = "namaste", lang: str = "hi-IN") -> Any:
    def handle(request: httpx.Request) -> httpx.Response:
        calls.append(request)
        return httpx.Response(200, json={"transcript": transcript, "language_code": lang, "request_id": "r"})

    return handle


def test_rest_stt_sends_wav_model_and_language() -> None:
    calls: list[httpx.Request] = []
    engine = SarvamSttEngine(KEY, client=client(stt_handler(calls)))
    out = engine.transcribe(b"\x00\x01" * 1600, None)
    assert (out.text, out.language) == ("namaste", "hi")
    body = calls[0].content
    assert calls[0].headers["api-subscription-key"] == KEY
    assert b'name="model"' in body and b"saaras:v4" in body and b"unknown" in body and b"RIFF" in body
    assert engine.name == "sarvam/saaras:v4"


def test_rest_stt_splits_audio_over_30_seconds() -> None:
    calls: list[httpx.Request] = []
    engine = SarvamSttEngine(KEY, client=client(stt_handler(calls, "part", "en-IN")))
    out = engine.transcribe(b"\x00" * (MAX_REST_BYTES + 3200), "en")
    assert len(calls) == 2 and out.text == "part part" and out.language == "en"
    assert b"en-IN" in calls[0].content
    assert SarvamSttEngine(KEY, client=client(stt_handler([]))).transcribe(b"", "en").text == ""


def test_rest_stt_errors() -> None:
    quota = SarvamSttEngine(KEY, client=client(lambda r: httpx.Response(402)))
    with pytest.raises(SarvamQuotaError) as info:
        quota.transcribe(b"\x00\x00", "en")
    assert KEY not in str(info.value) and info.value.retryable is False
    odd = SarvamSttEngine(KEY, client=client(lambda r: httpx.Response(200, json=["x"])))
    with pytest.raises(SarvamError, match="unexpected"):
        odd.transcribe(b"\x00\x00", "en")
    bad_json = SarvamSttEngine(KEY, client=client(lambda r: httpx.Response(200, content=b"{")))
    with pytest.raises(SarvamError):
        bad_json.transcribe(b"\x00\x00", "en")


# ---------- STT realtime ----------


class FakeWs:
    def __init__(self, replies: list[str | bytes] | None = None) -> None:
        self.sent: list[dict[str, Any]] = []
        self.inbox: deque[str | bytes | Exception] = deque(replies or [])
        self.on_flush: list[str] = []
        self.closed = False

    def send(self, message: str) -> None:
        payload = json.loads(message)
        self.sent.append(payload)
        if payload.get("type") == "flush":
            self.inbox.extend(self.on_flush)

    def recv(self, timeout: float | None = None) -> str | bytes:
        if not self.inbox:
            raise TimeoutError
        item = self.inbox.popleft()
        if isinstance(item, Exception):
            raise item
        return item

    def close(self) -> None:
        self.closed = True


def data(text: str, lang: str = "hi-IN") -> str:
    return json.dumps({"type": "data", "data": {"transcript": text, "language_code": lang}})


def test_realtime_engine_opens_ws_with_query_and_key() -> None:
    seen: dict[str, Any] = {}
    ws = FakeWs()

    def connect(url: str, headers: dict[str, str]) -> FakeWs:
        seen.update(url=url, headers=headers)
        return ws

    engine = SarvamRealtimeSttEngine(KEY, connect=connect, client=client(stt_handler([])))
    stream = engine.open_stream("hi")
    assert "model=saaras%3Av4" in seen["url"] and "language-code=hi-IN" in seen["url"]
    assert "sample_rate=16000" in seen["url"] and seen["headers"] == {"api-subscription-key": KEY}
    stream.close()
    assert ws.closed
    assert engine.transcribe(b"\x00\x00", "hi").text == "namaste"  # REST still available


def test_realtime_engine_connect_failure_hides_details() -> None:
    def connect(url: str, headers: dict[str, str]) -> FakeWs:
        raise OSError(f"refused {headers}")

    with pytest.raises(SarvamError) as info:
        SarvamRealtimeSttEngine(KEY, connect=connect).open_stream(None)
    assert KEY not in str(info.value) and "OSError" in str(info.value)


def test_realtime_stream_accumulates_segments_and_flushes() -> None:
    ws = FakeWs([json.dumps({"type": "events", "data": {"signal_type": "START_SPEECH"}}), data("hello")])
    ws.on_flush = [json.dumps({"type": "events"}), data("world", "en-IN")]
    stream = SarvamRealtimeStream(ws, "en", flush_wait_s=0.5)
    assert stream.accept(b"\x01\x00" * 160) == "hello"
    audio = ws.sent[0]["audio"]
    assert base64.b64decode(audio["data"]) == b"\x01\x00" * 160 and audio["sample_rate"] == STT_SAMPLE_RATE
    out = stream.finish()
    assert out.text == "hello world" and out.language == "en"
    assert ws.sent[-1] == {"type": "flush"}
    ws.on_flush = []
    assert stream.finish().text == "" and stream.finish().language == "en"  # utterance state was reset


def test_realtime_stream_ignores_junk_and_raises_on_errors() -> None:
    ws = FakeWs([b"\xff", "not json", json.dumps([1]), json.dumps({"type": "data", "data": "x"})])
    stream = SarvamRealtimeStream(ws, None, flush_wait_s=0.05)
    assert stream.accept(b"\x00\x00") == ""
    assert stream.finish().text == ""
    ws.inbox.append(json.dumps({"type": "error", "data": {"message": "bad audio"}}))
    with pytest.raises(SarvamError, match="error message"):
        stream.accept(b"\x00\x00")
    ws.inbox.append(ConnectionError("closed"))
    with pytest.raises(SarvamError, match="receive failed"):
        stream.accept(b"\x00\x00")

    class BrokenWs(FakeWs):
        def send(self, message: str) -> None:
            raise ConnectionError("closed")

    with pytest.raises(SarvamError, match="send failed"):
        SarvamRealtimeStream(BrokenWs(), "en").accept(b"\x00\x00")


def test_build_sarvam_stt_modes() -> None:
    assert type(build_sarvam_stt(KEY)) is SarvamSttEngine
    assert isinstance(build_sarvam_stt(KEY, "realtime"), SarvamRealtimeSttEngine)
    realtime = build_sarvam_stt(KEY, "realtime", "https://mock.sarvam.test/")
    assert isinstance(realtime, SarvamRealtimeSttEngine)
    assert realtime._url == "https://mock.sarvam.test/speech-to-text"
    assert realtime._ws_url == "wss://mock.sarvam.test/speech-to-text-realtime/ws"
    assert build_sarvam_tts(KEY, base_url="https://mock.sarvam.test")._url == (
        "https://mock.sarvam.test/text-to-speech/stream"
    )
    with pytest.raises(SarvamError, match="SARVAM_STT_MODE"):
        build_sarvam_stt(KEY, "carrier-pigeon")
    with pytest.raises(SarvamError, match="SARVAM_API_KEY"):
        build_sarvam_stt("")


# ---------- TTS ----------


def tts_client(body: bytes, calls: list[httpx.Request], chunk: int = 7) -> httpx.Client:
    class Chunked(httpx.SyncByteStream):
        def __iter__(self) -> Any:
            for i in range(0, len(body), chunk):
                yield body[i : i + chunk]

    def handle(request: httpx.Request) -> httpx.Response:
        calls.append(request)
        return httpx.Response(200, stream=Chunked())

    return client(handle)


def test_tts_streams_raw_pcm_in_even_chunks() -> None:
    pcm = np.arange(50, dtype=np.int16).tobytes()
    calls: list[httpx.Request] = []
    engine = SarvamTtsEngine(KEY, speaker="anushka", client=tts_client(pcm, calls))
    chunks = list(engine.iter_pcm("Hello there.", "en"))
    assert all(len(c) % 2 == 0 for c in chunks) and b"".join(chunks) == pcm
    body = json.loads(calls[0].content)
    assert body["target_language_code"] == "en-IN" and body["model"] == "bulbul:v4-flash"
    assert body["speaker"] == "anushka" and body["speech_sample_rate"] == 24000
    assert calls[0].headers["api-subscription-key"] == KEY


def test_tts_strips_wav_header_split_across_chunks() -> None:
    pcm = np.arange(40, dtype=np.int16).tobytes()
    calls: list[httpx.Request] = []
    engine = SarvamTtsEngine(KEY, client=tts_client(pcm16_to_wav(pcm, 24000), calls, chunk=3))
    speech = engine.synthesize("नमस्ते", "hi")
    assert speech == Speech(pcm16=pcm, sample_rate=24000)
    assert "speaker" not in json.loads(calls[0].content)


def test_tts_long_text_is_split_into_requests() -> None:
    calls: list[httpx.Request] = []
    engine = SarvamTtsEngine(KEY, client=tts_client(b"\x00\x00", calls))
    engine.synthesize("word " * 400, "en")
    assert len(calls) == 2
    assert split_text("a b c", limit=3) == ["a", "b c"] and split_text("abcdef", limit=4) == ["abcd", "ef"]
    assert split_text("   ") == []


def test_tts_402_is_quota_error() -> None:
    engine = SarvamTtsEngine(KEY, client=client(lambda r: httpx.Response(402)))
    with pytest.raises(SarvamQuotaError):
        engine.synthesize("hi", "en")


def test_tts_falls_back_for_languages_bulbul_does_not_speak() -> None:
    built: list[FakeTtsEngine] = []

    def make() -> FakeTtsEngine:
        built.append(FakeTtsEngine(sample_rate=16000))
        return built[-1]

    engine = SarvamTtsEngine(KEY, fallback=make, client=client(lambda r: httpx.Response(500)))
    assert engine.supports("ta") and engine.supports("or-IN") and not engine.supports("fr")
    speech = engine.synthesize("bonjour", "fr")
    engine.synthesize("encore", "fr")
    assert len(built) == 1 and built[0].calls[0] == ("bonjour", "fr")  # built once, lazily
    assert speech.sample_rate == 24000
    assert len(speech.pcm16) // 2 == round(16000 * 7 * 50 / 1000 * 24000 / 16000)
    with pytest.raises(ValueError, match="fallback"):
        SarvamTtsEngine(KEY).synthesize("hallo", "de")


def test_resample() -> None:
    pcm = np.array([0, 100, 200, 300], dtype=np.int16).tobytes()
    assert resample_pcm16(pcm, 16000, 16000) == pcm and resample_pcm16(b"", 8000, 16000) == b""
    assert len(resample_pcm16(pcm, 16000, 32000)) == 16


# ---------- factory registration ----------


def test_pipeline_builds_sarvam_engines(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("SARVAM_API_KEY", KEY)
    monkeypatch.setenv("SARVAM_STT_MODE", "realtime")
    cfg = VoiceConfig(stt_provider="sarvam", tts_provider="sarvam", models_root=tmp_path)
    assert isinstance(build_stt_engine(cfg), SarvamRealtimeSttEngine)
    assert isinstance(build_tts_engine(cfg), SarvamTtsEngine)
    assert stt_language(cfg) is None  # Saaras detects the language itself


def test_factory_piper_fallback_is_lazy(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    import demo_agent.voice.tts.piper as piper

    made: list[dict[str, Path]] = []

    class FakePiper(FakeTtsEngine):
        def __init__(self, voices: dict[str, Path]) -> None:
            super().__init__()
            made.append(voices)

    monkeypatch.setattr(piper, "PiperEngine", FakePiper)
    s = settings(sarvam_api_key=SecretStr(KEY), sarvam_tts_speaker="meera")
    engine = sarvam_factory.sarvam_tts_engine(tmp_path, ("en", "hi"), s)
    assert made == []
    engine.synthesize("bonjour", "fr")
    assert set(made[0]) == {"en", "hi"} and made[0]["en"].parent == tmp_path / "piper"
    assert type(sarvam_factory.sarvam_stt_engine(s)) is SarvamSttEngine
