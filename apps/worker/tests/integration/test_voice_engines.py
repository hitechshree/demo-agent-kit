"""Real local engines on the downloaded models; skipped when models or the local-voice extra are missing."""

from __future__ import annotations

import importlib.util
from pathlib import Path

import pytest

from demo_agent.spikes.voice_bench import read_wav
from demo_agent.voice.models import models_dir, whisper_dir
from demo_agent.voice.pipeline import PIPER_VOICES, VOSK_MODELS

pytestmark = pytest.mark.integration
ROOT = models_dir()
SPEECH, RATE = read_wav(
    Path(__file__).parent / "fixtures" / "speech_en.wav"
)  # "Can you show me ..." at 16 kHz


def need(path: Path, module: str) -> None:
    if importlib.util.find_spec(module) is None or not path.exists():
        pytest.skip(f"{module} or {path.name} not installed (make voice-models)")


def test_faster_whisper_transcribes_english() -> None:
    need(whisper_dir("base", ROOT), "faster_whisper")
    from demo_agent.voice.stt.faster_whisper import FasterWhisperEngine

    out = FasterWhisperEngine(whisper_dir("base", ROOT), "base").transcribe(SPEECH, None)
    assert out.language == "en" and len(out.text.split()) >= 3


def test_vosk_transcribes_english() -> None:
    need(ROOT / "vosk" / VOSK_MODELS["en"], "vosk")
    from demo_agent.voice.stt.vosk import VoskEngine

    engine = VoskEngine({"en": ROOT / "vosk" / VOSK_MODELS["en"]})
    out = engine.transcribe(SPEECH, "en")
    assert out.language == "en" and len(out.text.split()) >= 3
    assert engine.languages == ("en",)
    assert engine.transcribe(SPEECH, "fr").language == "en"  # unknown language falls back to the default


@pytest.mark.parametrize("lang", ["en", "hi"])
def test_piper_speaks(lang: str) -> None:
    need(ROOT / "piper" / PIPER_VOICES[lang], "piper")
    from demo_agent.voice.tts.piper import PiperEngine

    engine = PiperEngine({lang: ROOT / "piper" / PIPER_VOICES[lang]}, default_language=lang)
    speech = engine.synthesize("Hello, here is the report." if lang == "en" else "नमस्ते, यह रिपोर्ट है।", lang)
    assert speech.sample_rate == engine.sample_rate and len(speech.pcm16) > speech.sample_rate // 2


def test_kokoro_speaks() -> None:
    need(ROOT / "kokoro" / "kokoro-v1.0.int8.onnx", "kokoro_onnx")
    from demo_agent.voice.tts.kokoro import KokoroEngine

    engine = KokoroEngine(ROOT / "kokoro" / "kokoro-v1.0.int8.onnx", ROOT / "kokoro" / "voices-v1.0.bin")
    speech = engine.synthesize("Hello, here is the report.", "en")
    assert speech.sample_rate == 24_000 and len(speech.pcm16) > 24_000
