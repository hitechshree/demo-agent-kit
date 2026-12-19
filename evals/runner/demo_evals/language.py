"""Cheap, dependency-free reply-language check for eval scoring (26 languages, ADR 0039).

1. Script: the non-Latin script with the most letters (vowel signs and other marks included) wins when it
   holds at least half of the letters; product names stay in Latin script, so they rarely tip the balance.
2. Inside a script shared by several languages:
   - Devanagari: marker words (hi, mr, ne, sa, kok, mai, doi, brx); Hindi when none matches;
   - Bengali-Assamese: the Assamese letters ৰ/ৱ mean Assamese, else Bengali;
   - Arabic: letters only Kashmiri, Sindhi or Urdu use (checked in that order), else Arabic.
3. Latin script: stopwords (en, es, de); English when none matches.

Good enough to tell whether the agent answered in the buyer's language; not a general language identifier.
"""

from __future__ import annotations

import re
import unicodedata

Ranges = tuple[tuple[int, int], ...]

SCRIPT_RANGES: dict[str, Ranges] = {
    "Deva": ((0x0900, 0x097F), (0xA8E0, 0xA8FF)),
    "Beng": ((0x0980, 0x09FF),),
    "Guru": ((0x0A00, 0x0A7F),),
    "Gujr": ((0x0A80, 0x0AFF),),
    "Orya": ((0x0B00, 0x0B7F),),
    "Taml": ((0x0B80, 0x0BFF),),
    "Telu": ((0x0C00, 0x0C7F),),
    "Knda": ((0x0C80, 0x0CFF),),
    "Mlym": ((0x0D00, 0x0D7F),),
    "Olck": ((0x1C50, 0x1C7F),),
    "Mtei": ((0xABC0, 0xABFF), (0xAAE0, 0xAAFF)),
    "Arab": ((0x0600, 0x06FF), (0x0750, 0x077F), (0x08A0, 0x08FF), (0xFB50, 0xFDFF), (0xFE70, 0xFEFF)),
}
SINGLE_LANGUAGE_SCRIPTS: dict[str, str] = {
    "Guru": "pa", "Gujr": "gu", "Orya": "or", "Taml": "ta", "Telu": "te", "Knda": "kn", "Mlym": "ml",
    "Olck": "sat", "Mtei": "mni",
}  # fmt: skip

DEVANAGARI_MARKERS: dict[str, frozenset[str]] = {
    "hi": frozenset(["है", "हैं", "यह", "ये", "में", "आपके", "आप", "की"]),
    "mr": frozenset(
        [
            "आहे",
            "आहेत",
            "आणि",
            "येथे",
            "दाखवा",
            "तुमच्या",
            "हा",
            "मी",
            "दाखवतो",
            "नाही",
            "म्हणून",
            "याची",
            "करेल",
            "लावणे",
        ]
    ),
    "ne": frozenset(["छ", "छन्", "छु", "यो", "यी", "हुन्", "र", "तपाईं", "तपाईंको", "तपाईंका", "मैले", "देखाउँछ"]),
    "sa": frozenset(
        ["अस्ति", "सन्ति", "एतत्", "एतानि", "एषा", "एषः", "अत्र", "भवतः", "भवान्", "दर्शयतु", "दर्शयति", "च", "मया"]
    ),
    "kok": frozenset(
        [
            "आसा",
            "आसात",
            "आनी",
            "हांगा",
            "हांवें",
            "हांव",
            "दाखयात",
            "दाखयता",
            "म्हाका",
            "तुमचीं",
            "हें",
            "न्हय",
            "देखून",
            "उपरांत",
            "खातीर",
            "करतली",
            "करप",
            "बरें",
        ]
    ),
    "mai": frozenset(["अछि", "छथि", "छी", "अहाँक", "अहाँ", "एतय", "ई", "देखाउ", "देखबैत", "आ"]),
    "doi": frozenset(["ऐ", "एह्", "तुंदे", "तुंदा", "इत्थें", "दस्सो", "दसदी", "न", "ते", "मिगी"]),
    "brx": frozenset(["बेयो", "बेफोर", "नोंथांनि", "आरो", "आं", "दिन्थियो", "थाखाय", "बेयाव", "दं", "नङा"]),
}
ASSAMESE_LETTERS = frozenset("ৰৱ")  # ৰ ৱ
# Checked in order: Kashmiri vowel signs, then Sindhi-only letters, then Urdu letters (all absent in Arabic).
ARABIC_SCRIPT_MARKERS: tuple[tuple[str, frozenset[str]], ...] = (
    ("ks", frozenset("ٕٚٛۍٲٳۄؠ")),
    (
        "sd",
        frozenset("ڪڏڳٻڄڃٺٽٿڀڻڱڙڊڦ۽"),
    ),
    ("ur", frozenset("ےںٹڈڑہھ")),
)
# Kashmiri copula forms ("is"): a short sentence may carry none of the Kashmiri-only letters above.
KASHMIRI_WORDS = frozenset(unicodedata.normalize("NFC", w) for w in ("چھُ", "چھِ", "چھےٚ", "چھیٚ"))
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
_SPLIT = re.compile(r"[\s.,!?;:\"'()\[\]{}।॥؟،\u06d4᱾꯫]+")


def _script_of(ch: str) -> str | None:
    code = ord(ch)
    for script, ranges in SCRIPT_RANGES.items():
        if any(lo <= code <= hi for lo, hi in ranges):
            return script
    return None


def _is_letter(ch: str) -> bool:
    return unicodedata.category(ch)[0] in "LM"


def _dominant_script(text: str) -> str | None:
    counts: dict[str, int] = {}
    total = 0
    for ch in text:
        if not _is_letter(ch):
            continue
        total += 1
        script = _script_of(ch)
        if script is not None:
            counts[script] = counts.get(script, 0) + 1
    if not counts:
        return None
    best = max(counts, key=lambda s: counts[s])
    return best if counts[best] / total >= MIN_SCRIPT_SHARE else None


def _devanagari_language(text: str) -> str:
    words = [w for w in _SPLIT.split(unicodedata.normalize("NFC", text)) if w]
    scores = {lang: sum(w in markers for w in words) for lang, markers in DEVANAGARI_MARKERS.items()}
    best = max(scores, key=lambda lang: scores[lang])
    return best if scores[best] > scores["hi"] else "hi"


def _arabic_language(text: str) -> str:
    words = set(_SPLIT.split(unicodedata.normalize("NFC", text)))
    if words & KASHMIRI_WORDS:
        return "ks"
    chars = set(text)
    return next((lang for lang, marks in ARABIC_SCRIPT_MARKERS if chars & marks), "ar")


def _latin_language(text: str) -> str:
    words = [w.lower() for w in _WORD.findall(text)]
    scores = {lang: sum(w in stop for w in words) for lang, stop in STOPWORDS.items()}
    best = max(scores, key=lambda lang: scores[lang])
    return best if scores[best] > 0 else "en"


def detect(text: str) -> str | None:
    """Best-guess base language tag, or None when the text has no letters."""
    if not any(ch.isalpha() for ch in text):
        return None
    script = _dominant_script(text)
    if script is None:
        return _latin_language(text)
    if script in SINGLE_LANGUAGE_SCRIPTS:
        return SINGLE_LANGUAGE_SCRIPTS[script]
    if script == "Deva":
        return _devanagari_language(text)
    if script == "Beng":
        return "as" if set(text) & ASSAMESE_LETTERS else "bn"
    return _arabic_language(text)


def matches(text: str, expected: str) -> bool:
    return detect(text) == expected.split("-", 1)[0].lower()
