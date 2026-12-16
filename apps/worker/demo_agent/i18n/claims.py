"""Hard rule 8 in the session's languages (ADR 0039).

The speech filter's claim patterns are English (plus currency symbols and digits, which work in any script).
This adds each language's `claim_words` from its lines file:

- a number next to a money or percent word ("५०० रुपये", "20 por ciento") is a price claim: every number must
  appear in a chunk retrieved this turn, else the sentence becomes the will-confirm line;
- an offer word ("छूट", "descuento", "gratis") is a claim that only a chunk containing the same word supports.
  Chunks are usually English, so in practice these sentences become the will-confirm line (the safe side).
"""

from __future__ import annotations

import re
import unicodedata
from collections.abc import Sequence
from dataclasses import dataclass

from demo_agent.agent.speech_filter import SpeechFilter, ascii_digits, normalize_number
from demo_agent.i18n.languages import get
from demo_agent.i18n.lines import load_lines, lines_for

_NUMBER = re.compile(r"\d[\d,]*(?:\.\d+)?")
REASON = "unsupported_price"


def _fold(text: str) -> str:
    return ascii_digits(unicodedata.normalize("NFC", text)).lower()


_LATIN_END = 0x250  # Latin letters (incl. extended): inflection is spelled out, so match whole words


def _is_word_char(ch: str) -> bool:
    return unicodedata.category(ch)[0] in "LMN"


def has_word(text: str, word: str) -> bool:
    """`word` at a word start; for Latin-script words also at a word end ("euro" is not in "europa")."""
    if not _is_word_char(word[0]):
        return word in text  # a sign such as the Arabic percent sign follows the number directly
    whole = ord(word[0]) < _LATIN_END
    start = text.find(word)
    while start >= 0:
        end = start + len(word)
        if (start == 0 or not _is_word_char(text[start - 1])) and (
            not whole or end == len(text) or not _is_word_char(text[end])
        ):
            return True
        start = text.find(word, start + 1)
    return False


def _numbers(text: str) -> set[str]:
    return {normalize_number(n) for n in _NUMBER.findall(text)}


@dataclass(frozen=True)
class LocalizedClaimCheck:
    """Callable for `SpeechFilter(extra_claim_check=...)`."""

    amount_words: tuple[str, ...]
    offer_words: tuple[str, ...]

    @classmethod
    def for_languages(cls, languages: Sequence[str]) -> LocalizedClaimCheck:
        codes = dict.fromkeys(lang.code for lang in map(get, languages) if lang is not None)
        amount: list[str] = []
        offer: list[str] = []
        for code in codes:
            words = load_lines(code).claim_words
            amount += [_fold(w) for w in (*words.money, *words.percent)]
            offer += [_fold(w) for w in words.offer]
        return cls(tuple(dict.fromkeys(amount)), tuple(dict.fromkeys(offer)))

    def __call__(self, sentence: str, chunks: Sequence[str]) -> str | None:
        text = _fold(sentence)
        folded = [_fold(c) for c in chunks]
        if any(has_word(text, w) and not any(has_word(c, w) for c in folded) for w in self.offer_words):
            return REASON
        numbers = _numbers(text)
        if numbers and any(has_word(text, w) for w in self.amount_words):
            supported = set().union(*(_numbers(c) for c in folded)) if folded else set()
            if not numbers <= supported:
                return REASON
        return None


def speech_filter_for(language: str, languages: Sequence[str], *, channel: str = "widget") -> SpeechFilter:
    """Speech filter speaking the will-confirm line in `language`, checking claims in all session languages."""
    return SpeechFilter(
        lines_for(language).will_confirm,
        channel=channel,
        extra_claim_check=LocalizedClaimCheck.for_languages((language, *languages)),
    )
