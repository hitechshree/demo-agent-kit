"""Fillers (docs/build/04-worker.md section 10).

If no audio has been sent 900 ms after end of speech, play a short filler in the session language.
Fillers are synthesized once at session start; never the same one twice in a row; at most one per turn.
"""

from __future__ import annotations

import random
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, field

from demo_agent.i18n.lines import filler_texts

FILLER_TEXTS: dict[str, tuple[str, ...]] = filler_texts()  # per language, from i18n/lines/<lang>.yaml


@dataclass
class FillerPicker:
    """Chooses filler indices: no immediate repeat, max one per turn."""

    rng: random.Random = field(default_factory=random.Random)
    _last: dict[str, int] = field(default_factory=dict)
    _used_this_turn: bool = False

    def new_turn(self) -> None:
        self._used_this_turn = False

    def pick(self, language: str, count: int) -> int | None:
        if self._used_this_turn or count == 0:
            return None
        choices = [i for i in range(count) if i != self._last.get(language)] or [0]
        index = self.rng.choice(choices)
        self._last[language] = index
        self._used_this_turn = True
        return index


Synthesize = Callable[[str, str], Awaitable[bytes]]  # (text, language) -> PCM16 mono


@dataclass
class FillerCache:
    """Pre-generated filler audio per language (PCM16 mono at the TTS sample rate)."""

    audio: dict[str, tuple[bytes, ...]] = field(default_factory=dict)
    picker: FillerPicker = field(default_factory=FillerPicker)

    @classmethod
    async def build(cls, languages: Sequence[str], synthesize: Synthesize) -> FillerCache:
        audio = {
            lang: tuple([await synthesize(text, lang) for text in FILLER_TEXTS[lang]])
            for lang in languages
            if lang in FILLER_TEXTS
        }
        return cls(audio=audio)

    def take(self, language: str) -> bytes | None:
        picked = self.take_text(language)
        return None if picked is None else self.clip_for(language, picked)

    def take_text(self, language: str) -> str | None:
        """Pick this turn's filler (or None: already used, or no clips for the language)."""
        clips = self.audio.get(language, ())
        index = self.picker.pick(language, len(clips))
        return None if index is None else FILLER_TEXTS[language][index]

    def clip_for(self, language: str, text: str) -> bytes | None:
        texts = FILLER_TEXTS.get(language, ())
        clips = self.audio.get(language, ())
        return clips[texts.index(text)] if text in texts and len(clips) == len(texts) else None
