"""Reply-language switching (docs/build/04-worker.md section 10).

Switch when 2 consecutive final utterances, or 1 utterance of at least 6 words, are in a new supported
language. Unsupported or unknown languages never switch.
"""

from __future__ import annotations

from dataclasses import dataclass

LONG_UTTERANCE_WORDS = 6
CONSECUTIVE_TO_SWITCH = 2


def base_language(tag: str | None) -> str:
    """`hi-IN` -> `hi`; empty or unknown -> ``."""
    return (tag or "").strip().lower().replace("_", "-").split("-", 1)[0]


@dataclass(frozen=True)
class LanguageState:
    current: str
    candidate: str | None = None
    candidate_count: int = 0


@dataclass(frozen=True)
class LanguageUpdate:
    state: LanguageState
    switched: bool


class LanguageTracker:
    """Pure decision logic; the caller updates STT, TTS voice and `reply_language` and emits the event."""

    def __init__(self, supported: tuple[str, ...], default: str) -> None:
        self._supported = frozenset(base_language(s) for s in supported)
        if base_language(default) not in self._supported:
            raise ValueError("default language must be supported")
        self._default = base_language(default)

    def initial(self) -> LanguageState:
        return LanguageState(current=self._default)

    def observe(self, state: LanguageState, detected: str | None, text: str) -> LanguageUpdate:
        lang = base_language(detected)
        if not lang or lang == state.current or lang not in self._supported:
            # Same language (or one we cannot speak) resets any half-made switch.
            return LanguageUpdate(LanguageState(current=state.current), switched=False)
        count = state.candidate_count + 1 if state.candidate == lang else 1
        if count >= CONSECUTIVE_TO_SWITCH or len(text.split()) >= LONG_UTTERANCE_WORDS:
            return LanguageUpdate(LanguageState(current=lang), switched=True)
        return LanguageUpdate(
            LanguageState(state.current, candidate=lang, candidate_count=count), switched=False
        )


# Script ranges of the supported languages: a cheap, deterministic language id for typed chat and for
# transcripts without a language tag (04-worker.md section 10 "STT language tag or fast LID model").
_DEVANAGARI = (0x0900, 0x097F)


def detect_text_language(text: str) -> str | None:
    """`hi` for mostly Devanagari letters, `en` for mostly Latin letters, None when there are no letters."""
    devanagari = latin = 0
    for ch in text:
        code = ord(ch)
        if _DEVANAGARI[0] <= code <= _DEVANAGARI[1]:
            devanagari += 1
        elif ch.isascii() and ch.isalpha():
            latin += 1
    if devanagari == 0 and latin == 0:
        return None
    return "hi" if devanagari >= latin else "en"
