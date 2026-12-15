"""Piper (VITS, ONNX, CPU). One voice model per language."""

from __future__ import annotations

import threading
from pathlib import Path
from typing import Any

from demo_agent.voice.tts.base import Speech


class PiperEngine:
    def __init__(self, voices: dict[str, Path], default_language: str = "en") -> None:
        from piper_tts import PiperVoice  # local-voice extra

        self.name = "piper"
        self._voices: dict[str, Any] = {lang: PiperVoice.load(str(path)) for lang, path in voices.items()}
        self._default = default_language
        rates = {int(v.config.sample_rate) for v in self._voices.values()}
        if len(rates) != 1:
            raise ValueError("all Piper voices must share one sample rate")
        self.sample_rate = rates.pop()
        self._lock = threading.Lock()

    def synthesize(self, text: str, language: str) -> Speech:
        voice = self._voices.get(language) or self._voices[self._default]
        with self._lock:
            pcm = b"".join(chunk.audio_int16_bytes for chunk in voice.synthesize(text))
        return Speech(pcm16=pcm, sample_rate=self.sample_rate)
