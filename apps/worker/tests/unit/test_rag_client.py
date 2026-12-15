"""Knowledge search client (task 1.8): HTTP contract with Core.Api and the offline fake."""

from __future__ import annotations

import json
from uuid import UUID

import httpx
import pytest

from demo_agent.knowledge.rag_client import (
    SEARCH_PATH,
    FakeRagClient,
    HttpRagClient,
    KnowledgeChunk,
    RagError,
)

TOKEN = "worker-token-value"
CHUNK = {
    "chunk_id": "0193c712-0000-7000-8000-000000000001",
    "source_id": "0193c711-0000-7000-8000-000000000001",
    "doc_uri": "https://acme.test/pricing",
    "doc_title": "Pricing",
    "heading_path": ["Pricing", "Enterprise"],
    "text": "Enterprise includes SAML single sign-on.",
    "language": "en",
    "score": 0.81,
}


def _client(handler: httpx.MockTransport) -> httpx.AsyncClient:
    return httpx.AsyncClient(transport=handler)


@pytest.mark.asyncio
async def test_search_posts_query_with_worker_token_and_parses_results() -> None:
    seen: list[httpx.Request] = []

    def handle(request: httpx.Request) -> httpx.Response:
        seen.append(request)
        return httpx.Response(200, json={"results": [CHUNK]})

    async with _client(httpx.MockTransport(handle)) as http:
        result = await HttpRagClient(http, "http://core-api:8080/", TOKEN).search("  SAML?  ", top_k=3)

    request = seen[0]
    assert request.url == httpx.URL("http://core-api:8080" + SEARCH_PATH)
    assert request.headers["Authorization"] == f"Bearer {TOKEN}"
    assert json.loads(request.content) == {"query": "SAML?", "top_k": 3}
    assert len(result.results) == 1
    chunk = result.results[0]
    assert chunk.chunk_id == UUID(CHUNK["chunk_id"])  # type: ignore[arg-type]
    assert chunk.heading_path == ("Pricing", "Enterprise")
    assert chunk.score == pytest.approx(0.81)


@pytest.mark.asyncio
@pytest.mark.parametrize(
    ("response", "message"),
    [
        (httpx.Response(403, json={}), "answered 403"),
        (httpx.Response(200, content=b"not json"), "malformed"),
        (httpx.Response(200, content=b" " * (1024 * 1024 + 1)), "too large"),
    ],
)
async def test_search_errors_never_leak_the_token(response: httpx.Response, message: str) -> None:
    async with _client(httpx.MockTransport(lambda _: response)) as http:
        with pytest.raises(RagError, match=message) as error:
            await HttpRagClient(http, "http://core-api:8080", TOKEN).search("pricing")
    assert TOKEN not in str(error.value)


@pytest.mark.asyncio
async def test_search_reports_unreachable_core_api() -> None:
    def fail(request: httpx.Request) -> httpx.Response:
        raise httpx.ConnectError("refused", request=request)

    async with _client(httpx.MockTransport(fail)) as http:
        with pytest.raises(RagError, match="unreachable: ConnectError"):
            await HttpRagClient(http, "http://core-api:8080", TOKEN).search("pricing")


@pytest.mark.asyncio
@pytest.mark.parametrize(("query", "top_k"), [("   ", 5), ("x" * 501, 5), ("ok", 0), ("ok", 9)])
async def test_invalid_arguments_are_rejected_before_any_call(query: str, top_k: int) -> None:
    async with _client(httpx.MockTransport(lambda _: httpx.Response(500))) as http:
        with pytest.raises(ValueError):
            await HttpRagClient(http, "http://core-api:8080", TOKEN).search(query, top_k)


@pytest.mark.asyncio
async def test_fake_ranks_by_shared_words_and_records_queries() -> None:
    sso = KnowledgeChunk.model_validate(CHUNK)
    other = sso.model_copy(
        update={"chunk_id": UUID("0193c712-0000-7000-8000-000000000002"), "text": "Reports export to CSV."}
    )
    fake = FakeRagClient((other, sso))

    result = await fake.search("Does enterprise have SAML?", top_k=2)

    assert [c.text for c in result.results] == [sso.text]
    assert result.results[0].score == pytest.approx(0.5)
    assert fake.queries == [("Does enterprise have SAML?", 2)]


@pytest.mark.asyncio
async def test_fake_can_simulate_an_outage() -> None:
    fake = FakeRagClient(error=RagError("knowledge search answered 503"))
    with pytest.raises(RagError):
        await fake.search("pricing")
    assert fake.queries == [("pricing", 5)]
