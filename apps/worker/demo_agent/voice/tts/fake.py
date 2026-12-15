"""Deterministic TTS for tests: a quiet 440 Hz tone, 50 ms per character (hard rule 11)."""

from __future__ import annotations

from dataclasses import dataclass, field

import numpy as np

from demo_agent.voice.tts.base import Speech

FAKE_SAMPLE_RATE = 16_000
MS_PER_CHAR = 50


@dataclass
class FakeTtsEngine:
    name: str = "fake"
    sample_rate: int = FAKE_SAMPLE_RATE
    calls: list[tuple[str, str]] = field(default_factory=list)

    def synthesize(self, text: str, language: str) -> Speech:
        self.calls.append((text, language))
        n = self.sample_rate * MS_PER_CHAR * max(1, len(text)) // 1000
        t = np.arange(n) / self.sample_rate
        tone = (0.2 * np.sin(2 * np.pi * 440 * t) * 32767).astype(np.int16)
        return Speech(pcm16=tone.tobytes(), sample_rate=self.sample_rate)
