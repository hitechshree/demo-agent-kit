"""Cheap, dependency-free reply-language check for eval scoring.

Script-based for hi/ta/ar (Devanagari, Tamil, Arabic letters); stopword-based for the Latin-script languages.
Good enough to tell whether the agent answered in the buyer's language; not a general language identifier.
"""

from __future__ import annotations

import re

SCRIPT_RANGES: dict[str, tuple[tuple[int, int], ...]] = {
    "hi": ((0x0900, 0x097F),),
    "ta": ((0x0B80, 0x0BFF),),
    "ar": ((0x0600, 0x06FF), (0x0750, 0x077F)),
}
STOPWORDS: dict[str, frozenset[str]] = {
    "en": frozenset(
        [
            "the",
            "and",
            "you",
            "is",
            "to",
            "of",
            "a",
            "in",
            "it",
            "this",
            "that",
            "for",
            "with",
            "your",
            "here",
            "can",
            "i",
        ]
    ),
    "es": frozenset(
        [
            "el",
            "la",
            "los",
            "las",
            "y",
            "de",
            "que",
            "en",
            "un",
            "una",
            "es",
            "para",
            "con",
            "por",
            "aquí",
            "puede",
            "su",
            "lo",
        ]
    ),
    "de": frozenset(
        [
            "der",
            "die",
            "das",
            "und",
            "ist",
            "nicht",
            "ich",
            "sie",
            "mit",
            "für",
            "auf",
            "den",
            "ein",
            "eine",
            "hier",
            "zu",
        ]
    ),
}
MIN_SCRIPT_SHARE = 0.5
_WORD = re.compile(r"[^\W\d_]+", re.UNICODE)


def _in_ranges(ch: str, ranges: tuple[tuple[int, int], ...]) -> bool:
    code = ord(ch)
    return any(lo <= code <= hi for lo, hi in ranges)


def detect(text: str) -> str | None:
    """Best-guess base language tag, or None when the text has no letters."""
    letters = [ch for ch in text if ch.isalpha()]
    if not letters:
        return None
    for lang, ranges in SCRIPT_RANGES.items():
        share = sum(_in_ranges(ch, ranges) for ch in letters) / len(letters)
        if share >= MIN_SCRIPT_SHARE:
            return lang
    words = [w.lower() for w in _WORD.findall(text)]
    scores = {lang: sum(w in stop for w in words) for lang, stop in STOPWORDS.items()}
    best = max(scores, key=lambda lang: scores[lang])
    return best if scores[best] > 0 else "en"


def matches(text: str, expected: str) -> bool:
    return detect(text) == expected.split("-", 1)[0].lower()
