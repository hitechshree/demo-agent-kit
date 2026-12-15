"""faster-whisper (CTranslate2, CPU int8). Multilingual with language auto-detect."""

from __future__ import annotations

import threading
import time
from pathlib import Path
from typing import Any

import numpy as np

from demo_agent.voice.stt.base import Transcript

CPU_THREADS = 4


class FasterWhisperEngine:
    def __init__(self, model_dir: Path, size: str) -> None:
        from faster_whisper import WhisperModel  # local-voice extra

        self.name = f"faster_whisper/{size}"
        self._model: Any = WhisperModel(
            str(model_dir), device="cpu", compute_type="int8", cpu_threads=CPU_THREADS
        )
        self._lock = threading.Lock()  # one decode at a time per model

    def transcribe(self, pcm16: bytes, language: str | None) -> Transcript:
        audio = np.frombuffer(pcm16, dtype=np.int16).astype(np.float32) / 32768.0
        started = time.monotonic_ns()
        with self._lock:
            segments, info = self._model.transcribe(
                audio,
                language=language,
                beam_size=1,  # greedy: latency over the last bit of accuracy
                condition_on_previous_text=False,
                vad_filter=False,  # audio is already VAD-segmented
                without_timestamps=True,
            )
            text = " ".join(s.text.strip() for s in segments).strip()
        return Transcript(
            text=text,
            language=str(info.language or language or ""),
            duration_ms=(time.monotonic_ns() - started) // 1_000_000,
        )
