"""Task 1.6: tool-aware streaming in the LLM adapters, and the embedding adapters."""

from __future__ import annotations

import json
from typing import Any

import httpx
import pytest
import respx

from demo_agent.providers.embeddings import (
    EmbeddingError,
    FakeEmbeddings,
    OllamaEmbeddings,
    OpenAICompatEmbeddings,
    cosine,
)
from demo_agent.providers.llm import (
    ChatMessage,
    FakeLlmProvider,
    LlmError,
    LlmResponse,
    OllamaProvider,
    OpenAICompatProvider,
    RoutingProvider,
    TextDelta,
    ToolSpec,
    stream_events,
)

MSG = [ChatMessage(role="user", content="hi")]
TOOL = ToolSpec("click", "Click", {"type": "object"})


async def collect(it: Any) -> list[Any]:
    return [e async for e in it]


def ndjson(*rows: dict[str, Any]) -> bytes:
    return "\n".join(json.dumps(r) for r in rows).encode()


@respx.mock
async def test_ollama_stream_yields_text_then_tool_calls() -> None:
    respx.post("http://o.test/api/chat").respond(
        content=ndjson(
            {"message": {"content": "Opening "}},
            {"message": {"content": "<think>x</think>now."}},
            {
                "message": {
                    "content": "",
                    "tool_calls": [{"function": {"name": "click", "arguments": {"element_id": 3}}}],
                }
            },
            {
                "done": True,
                "prompt_eval_count": 12,
                "eval_count": 4,
                "load_duration": 0,
                "prompt_eval_duration": 1000000,
            },
        )
    )
    events = await collect(OllamaProvider("http://o.test").stream("ollama/m", MSG, (TOOL,)))
    texts = [e.text for e in events if isinstance(e, TextDelta)]
    final = events[-1]
    assert "".join(texts) == "Opening now."
    assert isinstance(final, LlmResponse) and final.text == "Opening now."
    assert final.tool_calls[0].name == "click" and final.tool_calls[0].arguments == {"element_id": 3}
    assert final.input_tokens == 12 and final.output_tokens == 4


@respx.mock
async def test_ollama_stream_errors_become_llm_error() -> None:
    respx.post("http://o.test/api/chat").respond(content=ndjson({"error": "model not found"}))
    with pytest.raises(LlmError):
        await collect(OllamaProvider("http://o.test").stream("ollama/m", MSG))
    respx.post("http://o.test/api/chat").respond(status_code=500)
    with pytest.raises(LlmError):
        await collect(OllamaProvider("http://o.test").stream("ollama/m", MSG))


def sse(*chunks: dict[str, Any]) -> bytes:
    return ("".join(f"data: {json.dumps(ch)}\n\n" for ch in chunks) + "data: [DONE]\n\n").encode()


@respx.mock
async def test_openai_stream_assembles_tool_call_deltas() -> None:
    respx.post("https://api.test/v1/chat/completions").respond(
        content=sse(
            {"choices": [{"delta": {"content": "Sure. "}}]},
            {
                "choices": [
                    {
                        "delta": {
                            "tool_calls": [
                                {"index": 0, "id": "c1", "function": {"name": "cli", "arguments": '{"elem'}}
                            ]
                        }
                    }
                ]
            },
            {
                "choices": [
                    {
                        "delta": {
                            "tool_calls": [
                                {"index": 0, "function": {"name": "ck", "arguments": 'ent_id": 2}'}}
                            ]
                        }
                    }
                ]
            },
            {"choices": [], "usage": {"prompt_tokens": 7, "completion_tokens": 3}},
        )
    )
    provider = OpenAICompatProvider("https://api.test/v1", api_key="k")
    events = await collect(provider.stream("openai/m", MSG, (TOOL,)))
    final = events[-1]
    assert [e.text for e in events if isinstance(e, TextDelta)] == ["Sure. "]
    assert final.tool_calls[0].id == "c1" and final.tool_calls[0].name == "click"
    assert final.tool_calls[0].arguments == {"element_id": 2}
    assert final.input_tokens == 7 and final.output_tokens == 3


@respx.mock
async def test_openai_stream_http_error() -> None:
    respx.post("https://api.test/v1/chat/completions").respond(status_code=429)
    with pytest.raises(LlmError):
        await collect(OpenAICompatProvider("https://api.test/v1").stream("openai/m", MSG))


async def test_routing_stream_and_unknown_prefix() -> None:
    fake = FakeLlmProvider(script=[LlmResponse("Hello there.", (), "fake/m")])
    router = RoutingProvider({"fake": fake})
    events = await collect(router.stream("fake/m", MSG))
    assert isinstance(events[-1], LlmResponse) and events[-1].text == "Hello there."
    with pytest.raises(LlmError):
        await collect(router.stream("nope/m", MSG))


async def test_stream_events_falls_back_to_complete() -> None:
    class CompleteOnly:
        async def complete(self, model: str, messages: Any, tools: Any = ()) -> LlmResponse:
            return LlmResponse("One shot.", (), model)

        async def stream_text(self, model: str, messages: Any) -> Any:  # pragma: no cover - unused
            yield ""

    events = await collect(stream_events(CompleteOnly(), "x/m", MSG))
    assert events[0] == TextDelta("One shot.") and isinstance(events[1], LlmResponse)


# ------------------------------------------------------------------ embeddings


def test_cosine() -> None:
    assert cosine([1, 0], [1, 0]) == pytest.approx(1.0)
    assert cosine([1, 0], [0, 1]) == 0.0
    assert cosine([], []) == 0.0 and cosine([1], [1, 2]) == 0.0 and cosine([0, 0], [0, 0]) == 0.0


async def test_fake_embeddings_similar_wording_scores_high() -> None:
    a, b, other = await FakeEmbeddings().embed(["find a customer", "Find a Customer", "billing settings"])
    assert cosine(a, b) == pytest.approx(1.0) and cosine(a, other) < 0.5


@respx.mock
async def test_ollama_embeddings() -> None:
    route = respx.post("http://o.test/api/embed").respond(json={"embeddings": [[0.1, 0.2], [0.3, 0.4]]})
    out = await OllamaEmbeddings("http://o.test", "bge-m3").embed(["a", "b"])
    assert out == [[0.1, 0.2], [0.3, 0.4]]
    assert json.loads(route.calls[0].request.content) == {"model": "bge-m3", "input": ["a", "b"]}
    assert await OllamaEmbeddings("http://o.test", "m").embed([]) == []
    respx.post("http://o.test/api/embed").respond(json={"embeddings": [[0.1]]})
    with pytest.raises(EmbeddingError):
        await OllamaEmbeddings("http://o.test", "m").embed(["a", "b"])
    respx.post("http://o.test/api/embed").mock(side_effect=httpx.ConnectError("down"))
    with pytest.raises(EmbeddingError):
        await OllamaEmbeddings("http://o.test", "m").embed(["a"])


@respx.mock
async def test_openai_embeddings_sorted_by_index_and_errors() -> None:
    route = respx.post("https://api.test/v1/embeddings").respond(
        json={"data": [{"index": 1, "embedding": [2.0]}, {"index": 0, "embedding": [1.0]}]}
    )
    out = await OpenAICompatEmbeddings("https://api.test/v1", "e", api_key="k").embed(["a", "b"])
    assert out == [[1.0], [2.0]]
    assert route.calls[0].request.headers["Authorization"] == "Bearer k"
    assert await OpenAICompatEmbeddings("https://api.test/v1", "e").embed([]) == []
    respx.post("https://api.test/v1/embeddings").respond(json={"data": []})
    with pytest.raises(EmbeddingError):
        await OpenAICompatEmbeddings("https://api.test/v1", "e").embed(["a"])
    respx.post("https://api.test/v1/embeddings").respond(status_code=500)
    with pytest.raises(EmbeddingError):
        await OpenAICompatEmbeddings("https://api.test/v1", "e").embed(["a"])
