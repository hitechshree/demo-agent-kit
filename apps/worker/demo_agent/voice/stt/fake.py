"""Scripted STT for tests (hard rule 11)."""

from __future__ import annotations

from dataclasses import dataclass, field

from demo_agent.voice.stt.base import Transcript


@dataclass
class FakeSttEngine:
    script: list[Transcript]
    name: str = "fake"
    calls: list[tuple[int, str | None]] = field(default_factory=list)

    def transcribe(self, pcm16: bytes, language: str | None) -> Transcript:
        self.calls.append((len(pcm16), language))
        return self.script.pop(0) if self.script else Transcript(text="", language=language or "en")
