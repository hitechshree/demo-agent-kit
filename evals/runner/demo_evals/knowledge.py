"""Eval knowledge base: a small, fixed set of document chunks per app, searched by keyword overlap.

Stands in for the RAG service (not built yet) so `search_knowledge` returns the same chunks in fake and live
runs, and the grounding check knows exactly what was retrieved.
"""

from __future__ import annotations

import re
from dataclasses import dataclass
from pathlib import Path

import yaml

_WORD = re.compile(r"[a-z0-9]+")
STOP = frozenset(
    [
        "a",
        "an",
        "the",
        "is",
        "are",
        "do",
        "does",
        "what",
        "how",
        "much",
        "can",
        "i",
        "you",
        "we",
        "our",
        "your",
        "of",
        "for",
        "to",
        "in",
        "on",
        "and",
        "or",
        "it",
    ]
)


@dataclass(frozen=True)
class Chunk:
    id: str
    title: str
    text: str
    keywords: frozenset[str]


def _words(text: str) -> set[str]:
    return {w for w in _WORD.findall(text.lower()) if w not in STOP}


class KnowledgeBase:
    def __init__(self, chunks: list[Chunk]) -> None:
        self._chunks = chunks

    @classmethod
    def load(cls, path: Path) -> KnowledgeBase:
        if not path.exists():
            return cls([])
        raw = yaml.safe_load(path.read_text(encoding="utf-8")) or {}
        chunks = [
            Chunk(
                id=str(c["id"]),
                title=str(c["title"]),
                text=str(c["text"]),
                keywords=frozenset(_words(f"{c['title']} {c['text']} {' '.join(c.get('keywords', []))}")),
            )
            for c in raw.get("chunks", [])
        ]
        return cls(chunks)

    def search(self, query: str, top_k: int = 3) -> list[Chunk]:
        q = _words(query)
        scored = [(len(q & c.keywords), c) for c in self._chunks]
        hits = [c for score, c in sorted(scored, key=lambda x: -x[0]) if score > 0]
        return hits[:top_k]
