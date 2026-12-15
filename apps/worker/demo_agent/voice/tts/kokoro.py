"""Kokoro-82M (ONNX int8, CPU). English and Hindi voices in one model."""

from __future__ import annotations

import threading
from pathlib import Path
from typing import Any

import numpy as np

from demo_agent.voice.tts.base import Speech

KOKORO_SAMPLE_RATE = 24_000
# language -> (voice, espeak language)
KOKORO_VOICES: dict[str, tuple[str, str]] = {"en": ("af_heart", "en-us"), "hi": ("hf_alpha", "hi")}


class KokoroEngine:
    def __init__(self, model_path: Path, voices_path: Path, default_language: str = "en") -> None:
        from kokoro_onnx import Kokoro  # local-voice extra

        self.name = "kokoro"
        self.sample_rate = KOKORO_SAMPLE_RATE
        self._model: Any = Kokoro(str(model_path), str(voices_path))
        self._default = default_language
        self._lock = threading.Lock()

    def synthesize(self, text: str, language: str) -> Speech:
        voice, lang = KOKORO_VOICES.get(language) or KOKORO_VOICES[self._default]
        with self._lock:
            samples, rate = self._model.create(text, voice=voice, speed=1.0, lang=lang)
        pcm = (np.clip(np.asarray(samples, dtype=np.float32), -1.0, 1.0) * 32767).astype(np.int16)
        if int(rate) != self.sample_rate:
            raise ValueError(f"unexpected Kokoro sample rate {rate}")
        return Speech(pcm16=pcm.tobytes(), sample_rate=self.sample_rate)
