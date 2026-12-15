"""Text embeddings behind an interface (CLAUDE.md hard rule 11): Ollama adapter, OpenAI-compatible adapter,
fake.

Used by playbook matching (04-worker.md section 9.1): the buyer utterance and the playbook intents are
embedded with
the same model, and compared by cosine similarity.
"""

from __future__ import annotations

import hashlib
import math
import re
from collections.abc import Sequence
from typing import Protocol

import httpx

EMBED_TIMEOUT_S = 10.0
FAKE_DIMENSIONS = 256
_WORD = re.compile(r"[\w']+", re.UNICODE)


class EmbeddingError(RuntimeError):
    """Embedding request failed. Messages never contain keys or input text."""


class EmbeddingProvider(Protocol):
    async def embed(self, texts: Sequence[str]) -> list[list[float]]: ...


def cosine(a: Sequence[float], b: Sequence[float]) -> float:
    if len(a) != len(b) or not a:
        return 0.0
    dot = sum(x * y for x, y in zip(a, b, strict=True))
    norm = math.sqrt(sum(x * x for x in a)) * math.sqrt(sum(y * y for y in b))
    return dot / norm if norm else 0.0


class OllamaEmbeddings:
    """Ollama `/api/embed` (keyless, local)."""

    def __init__(self, base_url: str, model: str, client: httpx.AsyncClient | None = None) -> None:
        self._base = base_url.rstrip("/")
        self._model = model
        self._client = client or httpx.AsyncClient(timeout=EMBED_TIMEOUT_S)

    async def embed(self, texts: Sequence[str]) -> list[list[float]]:
        if not texts:
            return []
        try:
            resp = await self._client.post(
                f"{self._base}/api/embed", json={"model": self._model, "input": list(texts)}
            )
            resp.raise_for_status()
            vectors = resp.json().get("embeddings") or []
        except (httpx.HTTPError, ValueError) as exc:
            raise EmbeddingError(f"ollama embed failed: {type(exc).__name__}") from None
        if len(vectors) != len(texts):
            raise EmbeddingError("ollama embed returned the wrong number of vectors")
        return [[float(x) for x in v] for v in vectors]


class OpenAICompatEmbeddings:
    """`/v1/embeddings` of OpenAI or any compatible server."""

    def __init__(
        self, base_url: str, model: str, api_key: str = "", client: httpx.AsyncClient | None = None
    ) -> None:
        self._base = base_url.rstrip("/")
        self._model = model
        self._headers = {"Authorization": f"Bearer {api_key}"} if api_key else {}
        self._client = client or httpx.AsyncClient(timeout=EMBED_TIMEOUT_S)

    async def embed(self, texts: Sequence[str]) -> list[list[float]]:
        if not texts:
            return []
        try:
            resp = await self._client.post(
                f"{self._base}/embeddings",
                json={"model": self._model, "input": list(texts)},
                headers=self._headers,
            )
            resp.raise_for_status()
            data = sorted(resp.json().get("data") or [], key=lambda d: int(d.get("index", 0)))
        except (httpx.HTTPError, ValueError) as exc:
            raise EmbeddingError(f"embeddings request failed: {type(exc).__name__}") from None
        if len(data) != len(texts):
            raise EmbeddingError("embeddings returned the wrong number of vectors")
        return [[float(x) for x in d.get("embedding") or []] for d in data]


class FakeEmbeddings:
    """Deterministic bag-of-words hashing vectors: similar wording gives a high cosine. For tests."""

    def __init__(self, dimensions: int = FAKE_DIMENSIONS) -> None:
        self._dims = dimensions
        self.calls = 0

    async def embed(self, texts: Sequence[str]) -> list[list[float]]:
        self.calls += 1
        return [self._vector(t) for t in texts]

    def _vector(self, text: str) -> list[float]:
        vector = [0.0] * self._dims
        for word in _WORD.findall(text.lower()):
            digest = hashlib.blake2b(word.encode("utf-8"), digest_size=8).digest()
            vector[int.from_bytes(digest[:4], "big") % self._dims] += 1.0
        return vector
