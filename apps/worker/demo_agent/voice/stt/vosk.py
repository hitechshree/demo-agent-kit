"""Vosk (Kaldi) small models: one model per language, no auto-detect."""

from __future__ import annotations

import json
import time
from pathlib import Path
from typing import Any

from demo_agent.voice.stt.base import STT_SAMPLE_RATE, Transcript


class VoskEngine:
    def __init__(self, model_dirs: dict[str, Path], default_language: str = "en") -> None:
        import vosk  # local-voice extra

        vosk.SetLogLevel(-1)
        self.name = "vosk/small"
        self._models: dict[str, Any] = {lang: vosk.Model(str(path)) for lang, path in model_dirs.items()}
        self._default = default_language
        self._recognizer_cls: Any = vosk.KaldiRecognizer

    @property
    def languages(self) -> tuple[str, ...]:
        return tuple(self._models)

    def open_stream(self, language: str | None) -> VoskStream:
        lang = language if language in self._models else self._default
        return VoskStream(self._recognizer_cls(self._models[lang], STT_SAMPLE_RATE), lang)

    def transcribe(self, pcm16: bytes, language: str | None) -> Transcript:
        lang = language if language in self._models else self._default
        started = time.monotonic_ns()
        recognizer = self._recognizer_cls(self._models[lang], STT_SAMPLE_RATE)
        recognizer.AcceptWaveform(pcm16)
        text = str(json.loads(recognizer.FinalResult()).get("text") or "")
        return Transcript(text=text, language=lang, duration_ms=(time.monotonic_ns() - started) // 1_000_000)


class VoskStream:
    """One Kaldi recognizer fed incrementally; Vosk's own endpoints split long speech into segments."""

    def __init__(self, recognizer: Any, language: str) -> None:
        self._recognizer = recognizer
        self._language = language
        self._done: list[str] = []  # segments Vosk already closed within this utterance

    def accept(self, pcm16: bytes) -> str:
        if self._recognizer.AcceptWaveform(pcm16):
            if text := str(json.loads(self._recognizer.Result()).get("text") or ""):
                self._done.append(text)
            return " ".join(self._done)
        partial = str(json.loads(self._recognizer.PartialResult()).get("partial") or "")
        return " ".join([*self._done, partial]).strip()

    def finish(self) -> Transcript:
        started = time.monotonic_ns()
        last = str(json.loads(self._recognizer.FinalResult()).get("text") or "")
        text = " ".join([*self._done, last]).strip()
        self._done = []
        return Transcript(
            text=text, language=self._language, duration_ms=(time.monotonic_ns() - started) // 1_000_000
        )
