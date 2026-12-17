"""Text embeddings behind an interface (CLAUDE.md hard rule 11): Ollama adapter, OpenAI-compatible adapter,
Sarvam adapter (ADR 0036), fake.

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
from pydantic import SecretStr

EMBED_TIMEOUT_S = 10.0
FAKE_DIMENSIONS = 256
# Stored vector size (`knowledge.chunks.embedding`, `core.playbooks.intent_embedding`): shorter vectors are
# zero-padded, which changes neither dot products nor norms (ADR 0017 decision 5).
STORED_DIMENSIONS = 1536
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
        self,
        base_url: str,
        model: str,
        api_key: str = "",
        client: httpx.AsyncClient | None = None,
        *,
        headers: dict[str, str] | None = None,
        url: str | None = None,
    ) -> None:
        self._base = base_url.rstrip("/")
        self._url = url or f"{self._base}/embeddings"
        self._model = model
        if headers is not None:
            self._headers = dict(headers)
        else:
            self._headers = {"Authorization": f"Bearer {api_key}"} if api_key else {}
        self._client = client or httpx.AsyncClient(timeout=EMBED_TIMEOUT_S)

    async def embed(self, texts: Sequence[str]) -> list[list[float]]:
        if not texts:
            return []
        try:
            resp = await self._client.post(
                self._url,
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


def pad_vector(vector: Sequence[float], size: int = STORED_DIMENSIONS) -> list[float]:
    """Zero-pads to the stored size (ADR 0017); a longer vector cannot be stored and is an error."""
    if len(vector) > size:
        raise EmbeddingError(f"embedding has {len(vector)} dimensions, more than the stored {size}")
    return [*vector, *([0.0] * (size - len(vector)))]


SARVAM_BASE_URL = "https://api.sarvam.ai"
# EmbeddingGemma task prefixes; the API does not add them (Sarvam docs, as recorded in ADR 0037).
QUERY_PREFIX = "task: search result | query: "
DOCUMENT_PREFIX = "title: none | text: "
SARVAM_BATCH = 16


class SarvamEmbeddings:
    """Sarvam AI embeddings (`embeddinggemma-2`), ADR 0036.

    OpenAI-compatible `POST {SARVAM_BASE_URL}/v2/embeddings` (`{model, input}` -> `{data: [{index,
    embedding}]}`, header `api-subscription-key`), 768-dimension vectors, task prefixes added by the caller:
    the facts recorded from Sarvam's docs in ADR 0037. The worker embeds buyer utterances and playbook
    intents, both short queries compared with each other, so both get `QUERY_PREFIX` (the control plane uses
    `DOCUMENT_PREFIX` for knowledge chunks). Every vector is checked against `expected_dim` (when given) and
    zero-padded to `pad_to` (1536, ADR 0017). Switching the embedding model requires re-ingesting every
    knowledge source and re-embedding playbook intents: vectors of different models are not comparable.
    """

    def __init__(
        self,
        api_key: str,
        model: str = "embeddinggemma-2",
        *,
        base_url: str = SARVAM_BASE_URL,
        prefix: str = QUERY_PREFIX,
        expected_dim: int | None = None,
        pad_to: int | None = STORED_DIMENSIONS,
        client: httpx.AsyncClient | None = None,
    ) -> None:
        if not api_key:
            raise EmbeddingError("SARVAM_API_KEY is required for sarvam embeddings")
        self._inner = OpenAICompatEmbeddings(
            "",
            model,
            client=client,
            headers={"api-subscription-key": api_key},
            url=f"{base_url.rstrip('/')}/v2/embeddings",
        )
        self._prefix = prefix
        self._expected = expected_dim
        self._pad_to = pad_to

    async def embed(self, texts: Sequence[str]) -> list[list[float]]:
        out: list[list[float]] = []
        for start in range(0, len(texts), SARVAM_BATCH):
            batch = [f"{self._prefix}{t}" for t in texts[start : start + SARVAM_BATCH]]
            out.extend(await self._inner.embed(batch))
        for vector in out:
            if self._expected is not None and len(vector) != self._expected:
                raise EmbeddingError(
                    f"sarvam embedding has {len(vector)} dimensions, EMBEDDING_DIM says {self._expected}"
                )
        return [pad_vector(v, self._pad_to) for v in out] if self._pad_to else out


class EmbeddingSettings(Protocol):
    @property
    def embedding_model(self) -> str: ...

    @property
    def embedding_dim(self) -> int: ...

    @property
    def ollama_base_url(self) -> str: ...

    @property
    def openai_api_key(self) -> SecretStr: ...

    @property
    def sarvam_api_key(self) -> SecretStr: ...

    @property
    def sarvam_base_url(self) -> str: ...


def build_embeddings(settings: EmbeddingSettings) -> EmbeddingProvider:
    """`EMBEDDING_MODEL` = `ollama/<m>`, `openai/<m>`, `sarvam/<m>` or `fake/<anything>`."""
    provider, sep, model = settings.embedding_model.partition("/")
    if not sep or not model:
        raise EmbeddingError(
            f"EMBEDDING_MODEL must look like provider/model, got {settings.embedding_model!r}"
        )
    if provider == "ollama":
        return OllamaEmbeddings(settings.ollama_base_url, model)
    if provider == "openai":
        key = settings.openai_api_key.get_secret_value()
        if not key:
            raise EmbeddingError("OPENAI_API_KEY is required for openai embeddings")
        return OpenAICompatEmbeddings("https://api.openai.com/v1", model, api_key=key)
    if provider == "sarvam":
        return SarvamEmbeddings(
            settings.sarvam_api_key.get_secret_value(),
            model,
            base_url=settings.sarvam_base_url,
            expected_dim=settings.embedding_dim,
        )
    if provider == "fake":
        return FakeEmbeddings()
    raise EmbeddingError(f"unknown embedding provider {provider!r}")
