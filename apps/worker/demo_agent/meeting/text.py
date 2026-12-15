"""Word-level helpers for transcript text: tokens, fuzzy name match (Levenshtein <= 1)."""

from __future__ import annotations

import re
from collections.abc import Sequence

_WORD = re.compile(r"[\w']+", re.UNICODE)
MIN_FUZZY_LEN = 3  # shorter tokens must match exactly: "a" is not "Eva"


def tokens(text: str) -> list[str]:
    return [t.lower().strip("'") for t in _WORD.findall(text) if t.strip("'")]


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
    for form in forms:
        if token == form:
            return True
        if min(len(token), len(form)) >= MIN_FUZZY_LEN and levenshtein(token, form) <= 1:
            return True
    return False


def find_name(words: Sequence[str], forms: Sequence[str]) -> int:
    """Index of the first token that matches the agent's name or an alias, or -1."""
    return next((i for i, w in enumerate(words) if matches_name(w, forms)), -1)
