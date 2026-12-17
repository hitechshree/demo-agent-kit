"""Builds the Sarvam STT/TTS engines from `WorkerSettings` (ADR 0036). Kept out of `pipeline.py` so the
factory change there stays two lines per provider."""

from __future__ import annotations

from pathlib import Path

from demo_agent.config import WorkerSettings
from demo_agent.voice.stt.sarvam import SarvamSttEngine, build_sarvam_stt
from demo_agent.voice.tts.base import TtsEngine
from demo_agent.voice.tts.sarvam import SarvamTtsEngine, build_sarvam_tts


def sarvam_stt_engine(settings: WorkerSettings | None = None) -> SarvamSttEngine:
    s = settings or WorkerSettings()
    return build_sarvam_stt(s.sarvam_api_key.get_secret_value(), s.sarvam_stt_mode, s.sarvam_base_url)


def sarvam_tts_engine(
    models_root: Path, languages: tuple[str, ...], settings: WorkerSettings | None = None
) -> SarvamTtsEngine:
    """Fallback for languages Bulbul does not speak: local Piper, loaded only when first needed."""
    s = settings or WorkerSettings()

    def piper_fallback() -> TtsEngine:
        from demo_agent.voice.pipeline import PIPER_VOICES
        from demo_agent.voice.tts.piper import PiperEngine

        voices = {
            lang: models_root / "piper" / PIPER_VOICES[lang] for lang in languages if lang in PIPER_VOICES
        }
        return PiperEngine(voices)

    return build_sarvam_tts(
        s.sarvam_api_key.get_secret_value(),
        speaker=s.sarvam_tts_speaker,
        fallback=piper_fallback,
        base_url=s.sarvam_base_url,
    )
