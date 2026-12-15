"""Knowledge search client: `POST /v1/knowledge/search` on Core.Api with the worker JWT (ADR 0017).

The tenant and the app come from the token's session on the server (hard rule 7); the worker sends
only the query and `top_k`. Returned chunk text is untrusted document text: callers must wrap it in
`<untrusted_doc>` before it reaches a prompt (hard rule 5).
`FakeRagClient` is the offline stand-in for tests (hard rule 11).
"""

from __future__ import annotations

import re
from typing import Protocol
from uuid import UUID

import httpx
from pydantic import BaseModel, ConfigDict, Field, ValidationError

SEARCH_PATH = "/v1/knowledge/search"
TIMEOUT_S = 3.0
MAX_BODY_BYTES = 1024 * 1024
MAX_QUERY_CHARS = 500
MIN_TOP_K = 1
MAX_TOP_K = 8
DEFAULT_TOP_K = 5


class _Model(BaseModel):
    model_config = ConfigDict(frozen=True, extra="ignore")


class KnowledgeChunk(_Model):
    """One retrieved passage. `text` is untrusted (hard rule 5)."""

    chunk_id: UUID
    source_id: UUID
    doc_uri: str
    doc_title: str | None = None
    heading_path: tuple[str, ...] = ()
    text: str
    language: str | None = None
    score: float


class KnowledgeSearchResult(_Model):
    results: tuple[KnowledgeChunk, ...] = Field(default=())


class RagError(RuntimeError):
    """Search failed; the message never contains the token or the query."""


class RagClient(Protocol):
    async def search(self, query: str, top_k: int = DEFAULT_TOP_K) -> KnowledgeSearchResult: ...


def _check(query: str, top_k: int) -> str:
    cleaned = query.strip()
    if not cleaned:
        raise ValueError("query must not be blank")
    if len(cleaned) > MAX_QUERY_CHARS:
        raise ValueError(f"query is longer than {MAX_QUERY_CHARS} characters")
    if not MIN_TOP_K <= top_k <= MAX_TOP_K:
        raise ValueError(f"top_k must be between {MIN_TOP_K} and {MAX_TOP_K}")
    return cleaned


class HttpRagClient:
    """Calls Core.Api; one shared `httpx.AsyncClient` per worker process."""

    def __init__(
        self, client: httpx.AsyncClient, core_api_url: str, worker_token: str, timeout_s: float = TIMEOUT_S
    ) -> None:
        self._client = client
        self._url = core_api_url.rstrip("/") + SEARCH_PATH
        self._token = worker_token
        self._timeout_s = timeout_s

    async def search(self, query: str, top_k: int = DEFAULT_TOP_K) -> KnowledgeSearchResult:
        cleaned = _check(query, top_k)
        try:
            response = await self._client.post(
                self._url,
                json={"query": cleaned, "top_k": top_k},
                headers={"Authorization": f"Bearer {self._token}"},
                timeout=self._timeout_s,
            )
        except httpx.HTTPError as exc:
            raise RagError(f"knowledge search unreachable: {type(exc).__name__}") from None
        if response.status_code != 200:
            raise RagError(f"knowledge search answered {response.status_code}")
        if len(response.content) > MAX_BODY_BYTES:
            raise RagError("knowledge search response too large")
        try:
            return KnowledgeSearchResult.model_validate_json(response.content)
        except ValidationError:
            raise RagError("knowledge search response malformed") from None


_WORD = re.compile(r"\w+", re.UNICODE)


class FakeRagClient:
    """In-memory search for tests: ranks the given chunks by shared words with the query; records queries."""

    def __init__(self, chunks: tuple[KnowledgeChunk, ...] = (), error: RagError | None = None) -> None:
        self._chunks = chunks
        self._error = error
        self.queries: list[tuple[str, int]] = []

    async def search(self, query: str, top_k: int = DEFAULT_TOP_K) -> KnowledgeSearchResult:
        cleaned = _check(query, top_k)
        self.queries.append((cleaned, top_k))
        if self._error is not None:
            raise self._error
        words = {w.lower() for w in _WORD.findall(cleaned)}
        scored: list[tuple[float, KnowledgeChunk]] = []
        for chunk in self._chunks:
            overlap = words & {w.lower() for w in _WORD.findall(chunk.text)}
            if overlap:
                score = round(len(overlap) / len(words), 6)
                scored.append((score, chunk.model_copy(update={"score": score})))
        scored.sort(key=lambda item: (-item[0], str(item[1].chunk_id)))
        return KnowledgeSearchResult(results=tuple(chunk for _, chunk in scored[:top_k]))
