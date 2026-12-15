"""Local voice model files (keyless mode, autonomous-prompt C3).

Every file has a pinned URL and SHA-256; a download that does not match is deleted and refused.
Run: `uv run python -m demo_agent.voice.models` (about 1.3 GB, into VOICE_MODELS_DIR).
"""

from __future__ import annotations

import hashlib
import os
import shutil
import sys
import tempfile
import zipfile
from dataclasses import dataclass
from pathlib import Path

import httpx
import structlog

log = structlog.get_logger(__name__)

DEFAULT_MODELS_DIR = Path.home() / ".cache" / "demo-agent" / "models"
_HF_PIPER = "https://huggingface.co/rhasspy/piper-voices/resolve/main"
_KOKORO = "https://github.com/thewh1teagle/kokoro-onnx/releases/download/model-files-v1.0"
_VOSK = "https://alphacephei.com/vosk/models"
_CHUNK = 1 << 20


@dataclass(frozen=True)
class ModelFile:
    name: str  # path under the models dir
    url: str
    sha256: str
    unzip: bool = False


# SHA-256 values: Hugging Face LFS ids for HF files; for GitHub/alphacephei files (no published digest) the
# value recorded on the first download on 2026-12-15, so every later download must match it.
MODEL_FILES: tuple[ModelFile, ...] = (
    ModelFile(
        "piper/en_US-lessac-medium.onnx",
        f"{_HF_PIPER}/en/en_US/lessac/medium/en_US-lessac-medium.onnx",
        "5efe09e69902187827af646e1a6e9d269dee769f9877d17b16b1b46eeaaf019f",
    ),
    ModelFile(
        "piper/en_US-lessac-medium.onnx.json",
        f"{_HF_PIPER}/en/en_US/lessac/medium/en_US-lessac-medium.onnx.json",
        "efe19c417bed055f2d69908248c6ba650fa135bc868b0e6abb3da181dab690a0",
    ),
    ModelFile(
        "piper/hi_IN-pratham-medium.onnx",
        f"{_HF_PIPER}/hi/hi_IN/pratham/medium/hi_IN-pratham-medium.onnx",
        "169964b0871667f6793416d4b35e97357a68ba1ad01df8580c28048989ee7693",
    ),
    ModelFile(
        "piper/hi_IN-pratham-medium.onnx.json",
        f"{_HF_PIPER}/hi/hi_IN/pratham/medium/hi_IN-pratham-medium.onnx.json",
        "b68edd2cd7950dd436314013b7cd12e9699e5a3f6fe5af5af94294cf6aa7b9fd",
    ),
    ModelFile(
        "kokoro/kokoro-v1.0.int8.onnx",
        f"{_KOKORO}/kokoro-v1.0.int8.onnx",
        "6e742170d309016e5891a994e1ce1559c702a2ccd0075e67ef7157974f6406cb",
    ),
    ModelFile(
        "kokoro/voices-v1.0.bin",
        f"{_KOKORO}/voices-v1.0.bin",
        "bca610b8308e8d99f32e6fe4197e7ec01679264efed0cac9140fe9c29f1fbf7d",
    ),
    ModelFile(
        "vosk/vosk-model-small-en-us-0.15.zip",
        f"{_VOSK}/vosk-model-small-en-us-0.15.zip",
        "30f26242c4eb449f948e42cb302dd7a686cb29a3423a8367f99ff41780942498",
        unzip=True,
    ),
    ModelFile(
        "vosk/vosk-model-small-hi-0.22.zip",
        f"{_VOSK}/vosk-model-small-hi-0.22.zip",
        "7c50a10866889f0ac21d912c20537a055a597ed09fc1d3e5bcd798f9f0017e48",
        unzip=True,
    ),
)
WHISPER_SIZES = ("base", "small")
# Hugging Face commit and model.bin SHA-256 per size (Systran/faster-whisper-<size>, checked 2026-12-15).
WHISPER_PINS = {
    "base": (
        "ebe41f70d5b6dfa9166e2c581c45c9c0cfc57b66",
        "d01c3014881c9c6f3133c182f3d2887eb6ca1c789a7538c5c007196857a0a6a9",
    ),
    "small": (
        "536b0662742c02347bc0e980a01041f333bce120",
        "3e305921506d8872816023e4c273e75d2419fb89b24da97b4fe7bce14170d671",
    ),
}


class ChecksumError(RuntimeError):
    pass


def models_dir() -> Path:
    return Path(os.environ.get("VOICE_MODELS_DIR") or DEFAULT_MODELS_DIR)


def sha256_of(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as fh:
        while block := fh.read(_CHUNK):
            digest.update(block)
    return digest.hexdigest()


def fetch(spec: ModelFile, root: Path, client: httpx.Client) -> Path:
    """Download one file if missing, verify it, unzip archives. Returns the local path."""
    target = root / spec.name
    if not target.exists():
        target.parent.mkdir(parents=True, exist_ok=True)
        partial = target.with_suffix(target.suffix + ".part")
        with client.stream("GET", spec.url, follow_redirects=True) as resp:
            resp.raise_for_status()
            with partial.open("wb") as fh:
                for block in resp.iter_bytes(_CHUNK):
                    fh.write(block)
        partial.replace(target)
    actual = sha256_of(target)
    if actual != spec.sha256:
        target.unlink()
        raise ChecksumError(f"{spec.name}: checksum mismatch, file deleted")
    if spec.unzip:
        _safe_unzip(target, target.parent)
    log.info("voice_model.ok", name=spec.name, sha256=actual)
    return target


def _safe_unzip(archive: Path, dest: Path) -> None:
    """Extract without letting entries escape `dest` (zip-slip). Top-level entries appear only when complete:
    extraction goes to a temporary folder first, so an interrupted run never leaves a half-unpacked model."""
    root = dest.resolve()
    staging = Path(tempfile.mkdtemp(prefix=".unzip-", dir=root))
    try:
        with zipfile.ZipFile(archive) as zf:
            for member in zf.infolist():
                if not (staging / member.filename).resolve().is_relative_to(staging):
                    raise ChecksumError(f"{archive.name}: unsafe path in archive")
            zf.extractall(staging)
        for entry in staging.iterdir():
            target = root / entry.name
            if target.exists():
                shutil.rmtree(target) if target.is_dir() else target.unlink()
            entry.replace(target)
    finally:
        shutil.rmtree(staging, ignore_errors=True)


def whisper_dir(size: str, root: Path | None = None) -> Path:
    return (root or models_dir()) / "whisper" / size


def fetch_whisper(size: str, root: Path) -> Path:
    from faster_whisper.utils import download_model  # local-voice extra

    revision, model_sha = WHISPER_PINS[size]
    out = whisper_dir(size, root)
    download_model(size, output_dir=str(out), revision=revision)  # huggingface_hub verifies LFS hashes
    if sha256_of(out / "model.bin") != model_sha:
        (out / "model.bin").unlink()
        raise ChecksumError(f"whisper {size}: model.bin checksum mismatch, file deleted")
    log.info("voice_model.ok", name=f"whisper/{size}", sha256=model_sha)
    return out


def main() -> int:
    root = models_dir()
    with httpx.Client(timeout=httpx.Timeout(60.0, read=300.0)) as client:
        for spec in MODEL_FILES:
            fetch(spec, root, client)
    for size in WHISPER_SIZES:
        fetch_whisper(size, root)
    return 0


if __name__ == "__main__":
    sys.exit(main())
