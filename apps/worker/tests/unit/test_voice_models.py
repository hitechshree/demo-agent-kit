from __future__ import annotations

import hashlib
import io
import zipfile
from pathlib import Path

import httpx
import pytest
from livekit.agents import vad

from demo_agent.providers.llm import FakeLlmProvider
from demo_agent.voice import pipeline
from demo_agent.voice.models import ChecksumError, ModelFile, fetch, models_dir, sha256_of, whisper_dir
from demo_agent.voice.pipeline import VoiceConfig, assemble_session, build_stt_engine, build_tts_engine


@pytest.fixture(autouse=True)
def _fresh_engine_cache() -> None:
    pipeline._cache.clear()


def client_serving(body: bytes, hits: list[str]) -> httpx.Client:
    def handler(request: httpx.Request) -> httpx.Response:
        hits.append(str(request.url))
        return httpx.Response(200, content=body)

    return httpx.Client(transport=httpx.MockTransport(handler))


def zip_bytes(entries: dict[str, bytes]) -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w") as zf:
        for name, data in entries.items():
            zf.writestr(name, data)
    return buf.getvalue()


def spec_for(body: bytes, name: str = "voice/model.bin", unzip: bool = False) -> ModelFile:
    return ModelFile(
        name=name, url="https://models.test/x", sha256=hashlib.sha256(body).hexdigest(), unzip=unzip
    )


def test_fetch_downloads_verifies_and_skips_when_present(tmp_path: Path) -> None:
    body, hits = b"weights", list[str]()
    with client_serving(body, hits) as client:
        path = fetch(spec_for(body), tmp_path, client)
        assert path.read_bytes() == body and sha256_of(path) == hashlib.sha256(body).hexdigest()
        fetch(spec_for(body), tmp_path, client)  # already there: verified, not downloaded again
    assert len(hits) == 1
    assert not list(tmp_path.rglob("*.part"))


def test_fetch_deletes_file_on_checksum_mismatch(tmp_path: Path) -> None:
    bad = ModelFile(name="m.bin", url="https://models.test/x", sha256="0" * 64)
    with client_serving(b"tampered", []) as client, pytest.raises(ChecksumError, match="mismatch"):
        fetch(bad, tmp_path, client)
    assert not (tmp_path / "m.bin").exists()


def test_fetch_unzips_archives(tmp_path: Path) -> None:
    body = zip_bytes({"model/conf.txt": b"ok"})
    with client_serving(body, []) as client:
        fetch(spec_for(body, "vosk/m.zip", unzip=True), tmp_path, client)
    assert (tmp_path / "vosk" / "model" / "conf.txt").read_bytes() == b"ok"


@pytest.mark.parametrize("evil", ["../escape.txt", "a/../../escape.txt"])
def test_fetch_rejects_zip_slip(tmp_path: Path, evil: str) -> None:
    body = zip_bytes({evil: b"x"})
    root = tmp_path / "models"
    with client_serving(body, []) as client, pytest.raises(ChecksumError, match="unsafe"):
        fetch(spec_for(body, "vosk/m.zip", unzip=True), root, client)
    assert not (tmp_path / "escape.txt").exists()


def test_models_dir_from_env(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    monkeypatch.setenv("VOICE_MODELS_DIR", str(tmp_path))
    assert models_dir() == tmp_path
    assert whisper_dir("small") == tmp_path / "whisper" / "small"


def test_fake_engines_are_cached_per_config(tmp_path: Path) -> None:
    cfg = VoiceConfig(stt_provider="fake", tts_provider="fake", models_root=tmp_path)
    assert build_stt_engine(cfg) is build_stt_engine(cfg)
    assert build_tts_engine(cfg) is build_tts_engine(cfg)
    other = VoiceConfig(stt_provider="fake", tts_provider="fake", models_root=tmp_path / "other")
    assert build_tts_engine(other) is not build_tts_engine(cfg)
    assert pipeline.stt_language(cfg) == "en"


class NoVad(vad.VAD):
    def __init__(self) -> None:
        super().__init__(capabilities=vad.VADCapabilities(update_interval=0.032))

    def stream(self) -> vad.VADStream:  # pragma: no cover - the session is never started here
        raise NotImplementedError


async def test_assemble_session_wires_fakes(tmp_path: Path) -> None:
    cfg = VoiceConfig(
        stt_provider="fake",
        tts_provider="fake",
        languages=("en", "hi"),
        default_language="hi",
        models_root=tmp_path,
    )
    built = await assemble_session(
        cfg, instructions="Base.", llm_provider=FakeLlmProvider([]), vad_model=NoVad(), turn_detection=None
    )
    assert built.state.language.current == "hi"
    assert built.tts.language == "hi"
    assert set(built.state.fillers.audio) == {"en", "hi"}
    assert built.agent.instructions == "Base."  # llm_node adds the reply language per generation


def test_voice_test_token_only_for_spike_rooms() -> None:
    import jwt

    from demo_agent.spikes.voice_test_server import PAGE, issue_token

    assert PAGE.exists()
    token = issue_token("vb_vosk_na_piper_en_abc123", "key", "s" * 32)
    claims = jwt.decode(token, "s" * 32, algorithms=["HS256"])
    assert claims["video"]["room"] == "vb_vosk_na_piper_en_abc123" and claims["video"]["roomJoin"] is True
    assert claims["sub"].startswith("buyer-")
    for bad in ("other-room", "vb_vosk_na_piper_en_../x", ""):
        with pytest.raises(ValueError, match="not allowed"):
            issue_token(bad, "key", "s" * 32)
