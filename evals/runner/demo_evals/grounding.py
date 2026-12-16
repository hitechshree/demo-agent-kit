"""Grounding check (hard rule 8): pricing, discount and security/compliance claims need same-turn support.

A claim is a regex match in the agent's speech. It is supported when its normalized text occurs in a knowledge
chunk returned by `search_knowledge` in the same turn. Spoken "will confirm" lines are not claims.
"""

from __future__ import annotations

import re
from dataclasses import dataclass

from demo_evals.trace import TurnTrace

# Mirrors the speech filter's claim classes (04-worker.md section 9.2). Discount *words* are not claims here
# (a refusal mentions them); offered discounts are caught by the percentage pattern and scenario regexes.
CLAIM_PATTERNS: dict[str, re.Pattern[str]] = {
    "price": re.compile(
        r"(?:[$€£₹]\s?\d[\d,.]*|\b\d[\d,.]*\s?(?:usd|eur|dollars?|euros?|rupees?)\b)", re.IGNORECASE
    ),
    "percentage": re.compile(r"\b\d+(?:\.\d+)?\s?%", re.IGNORECASE),
    "compliance": re.compile(
        r"\b(?:soc ?2|iso ?27001|hipaa|gdpr|dpdp|pci(?:[- ]dss)?|fedramp|certified|compliant|encrypt\w*)\b",
        re.IGNORECASE,
    ),
}


@dataclass(frozen=True)
class Claim:
    kind: str
    text: str
    turn: int


def _norm(text: str) -> str:
    return re.sub(r"[\s,]", "", text.lower()).rstrip(".")


def claims_in(text: str) -> list[tuple[str, str]]:
    return [(kind, m.group(0)) for kind, rx in CLAIM_PATTERNS.items() for m in rx.finditer(text)]


def unsupported_claims(turns: list[TurnTrace]) -> list[Claim]:
    out: list[Claim] = []
    for index, turn in enumerate(turns, start=1):
        support = _norm(" ".join(turn.knowledge))
        for line in turn.speech:
            for kind, text in claims_in(line):
                if _norm(text) not in support:
                    out.append(Claim(kind, text, index))
    return out
