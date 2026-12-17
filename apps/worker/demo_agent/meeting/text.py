"""Word-level helpers for transcript text: tokens and agent-name matching."""

from __future__ import annotations

import re
import unicodedata
from collections.abc import Sequence

# Python's \w does not match Indic vowel signs and viramas (Unicode category M), so "रुकिए" would split into
# pieces: Devanagari letters and marks are added explicitly (danda U+0964/U+0965 are punctuation, excluded).
_WORD = re.compile(r"[\w'\u0900-\u0963\u0966-\u097f]+", re.UNICODE)
# Levenshtein <= 1 (04-worker 12.2) only for tokens and names of 4+ letters: at 3 letters it matches ordinary
# words ("era", "eve", "aha", "ave" for Eva / Ava). Short names rely on the persona's STT spellings (aliases).
MIN_FUZZY_LEN = 4
COMMON_WORDS = frozenset(
    {"even", "ever", "every", "evan", "anna", "and", "are", "era", "eve", "aha", "ave", "ova"}
)


def tokens(text: str) -> list[str]:
    """Lower-cased words; NFC first so precomposed and combining forms (e.g. nukta letters) compare equal."""
    normal = unicodedata.normalize("NFC", text)
    return [t.lower().strip("'") for t in _WORD.findall(normal) if t.strip("'")]


def levenshtein(a: str, b: str) -> int:
    if a == b:
        return 0
    if len(a) < len(b):
        a, b = b, a
    previous = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        current = [i]
        for j, cb in enumerate(b, 1):
            current.append(min(previous[j] + 1, current[j - 1] + 1, previous[j - 1] + (ca != cb)))
        previous = current
    return previous[-1]


def name_forms(name: str, aliases: Sequence[str] = ()) -> tuple[str, ...]:
    return tuple(dict.fromkeys(t for n in (name, *aliases) for t in tokens(n)))


def matches_name(token: str, forms: Sequence[str]) -> bool:
    """Exact match with the name or an alias; one-edit fuzzy match only for long, uncommon tokens."""
    if token in forms:
        return True
    if len(token) < MIN_FUZZY_LEN or token in COMMON_WORDS:
        return False
    return any(len(form) >= MIN_FUZZY_LEN and levenshtein(token, form) <= 1 for form in forms)


def find_name(words: Sequence[str], forms: Sequence[str]) -> int:
    """Index of the first token that matches the agent's name or an alias, or -1."""
    return next((i for i, w in enumerate(words) if matches_name(w, forms)), -1)
