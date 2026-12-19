"""ADR 0036: Sarvam / generic OpenAI-compatible LLM routing, HTTP error mapping, Sarvam embeddings.

The mocked responses are SYNTHETIC (OpenAI-compatible shapes); they were not recorded from Sarvam's API.
"""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any

import httpx
import pytest
import respx
from pydantic import SecretStr

from demo_agent.config import WorkerSettings
from demo_agent.providers.embeddings import (
    STORED_DIMENSIONS,
    EmbeddingError,
    FakeEmbeddings,
    OllamaEmbeddings,
    OpenAICompatEmbeddings,
    SarvamEmbeddings,
    build_embeddings,
    pad_vector,
)
from demo_agent.providers.llm import (
    SARVAM_CHAT_BASE_URL,
    ChatMessage,
    LlmError,
    LlmQuotaError,
    LlmResponse,
    OpenAICompatProvider,
    TextDelta,
    ToolSpec,
    build_provider,
    build_provider_from_settings,
    http_error,
    provider_credentials,
    sarvam_provider,
)
from demo_agent.spikes import model_bakeoff as mb

MSG = [ChatMessage(role="user", content="show me the sales report")]
TOOL = ToolSpec("navigate", "Go to a page", {"type": "object"})
CHAT_URL = f"{SARVAM_CHAT_BASE_URL}/chat/completions"
KEY = "test-sarvam-key"


def sse(*chunks: dict[str, Any]) -> bytes:
    lines = [f"data: {json.dumps(c)}\n\n" for c in chunks]
    return ("".join(lines) + "data: [DONE]\n\n").encode()


@pytest.fixture(autouse=True)
def _no_real_keys(monkeypatch: pytest.MonkeyPatch) -> None:
    for name in ("SARVAM_API_KEY", "OPENAI_API_KEY", "LLM_OPENAI_BASE_URL", "LLM_OPENAI_API_KEY"):
        monkeypatch.delenv(name, raising=False)


def settings(**changes: Any) -> WorkerSettings:
    base: dict[str, Any] = {"_env_file": None}
    return WorkerSettings(**base, **changes)


# ---------- LLM ----------


@respx.mock
async def test_sarvam_complete_sends_subscription_key_and_parses_tool_calls() -> None:
    route = respx.post(CHAT_URL).mock(
        return_value=httpx.Response(
            200,
            json={
                "choices": [
                    {
                        "message": {
                            "content": "Opening it.",
                            "tool_calls": [
                                {
                                    "id": "c1",
                                    "function": {"name": "navigate", "arguments": '{"page": "sales"}'},
                                }
                            ],
                        }
                    }
                ],
                "usage": {"prompt_tokens": 12, "completion_tokens": 4},
            },
        )
    )
    out = await sarvam_provider(KEY).complete("sarvam/sarvam-105b", MSG, [TOOL])
    request = route.calls.last.request
    assert request.headers["api-subscription-key"] == KEY
    assert "authorization" not in request.headers
    body = json.loads(request.content)
    assert body["model"] == "sarvam-105b" and body["tools"][0]["function"]["name"] == "navigate"
    assert "reasoning_effort" in body and body["reasoning_effort"] is None  # reasoning off (ADR 0036/0037)
    assert out.text == "Opening it." and out.tool_calls[0].arguments == {"page": "sales"}
    assert (out.input_tokens, out.output_tokens) == (12, 4)


@respx.mock
async def test_sarvam_stream_yields_text_then_tool_calls() -> None:
    respx.post(CHAT_URL).mock(
        return_value=httpx.Response(
            200,
            content=sse(
                {"choices": [{"delta": {"content": "Sure, "}}]},
                {"choices": [{"delta": {"content": "opening."}}]},
                {
                    "choices": [
                        {"delta": {"tool_calls": [{"index": 0, "id": "t", "function": {"name": "navigate"}}]}}
                    ]
                },
                {
                    "choices": [
                        {"delta": {"tool_calls": [{"index": 0, "function": {"arguments": '{"page":"x"}'}}]}}
                    ]
                },
                {"choices": [], "usage": {"prompt_tokens": 3, "completion_tokens": 2}},
            ),
        )
    )
    events = [e async for e in sarvam_provider(KEY).stream("sarvam/sarvam-105b", MSG, [TOOL])]
    assert [e.text for e in events if isinstance(e, TextDelta)] == ["Sure, ", "opening."]
    final = events[-1]
    assert isinstance(final, LlmResponse)
    assert final.tool_calls[0].name == "navigate" and final.tool_calls[0].arguments == {"page": "x"}


@respx.mock
async def test_sarvam_stream_text() -> None:
    respx.post(CHAT_URL).mock(
        return_value=httpx.Response(200, content=sse({"choices": [{"delta": {"content": "Namaste"}}]}))
    )
    assert [t async for t in sarvam_provider(KEY).stream_text("sarvam/sarvam-105b", MSG)] == ["Namaste"]


@respx.mock
async def test_402_is_a_non_retryable_quota_error_everywhere() -> None:
    respx.post(CHAT_URL).mock(return_value=httpx.Response(402, json={"error": "no credits"}))
    provider = sarvam_provider(KEY)
    with pytest.raises(LlmQuotaError) as info:
        await provider.complete("sarvam/sarvam-105b", MSG)
    assert info.value.retryable is False and info.value.status == 402
    assert "credits" in str(info.value) and KEY not in str(info.value)
    with pytest.raises(LlmQuotaError):
        _ = [e async for e in provider.stream("sarvam/sarvam-105b", MSG)]
    with pytest.raises(LlmQuotaError):
        _ = [t async for t in provider.stream_text("sarvam/sarvam-105b", MSG)]


@pytest.mark.parametrize(
    ("status", "retryable"), [(429, True), (500, True), (503, True), (408, True), (400, False), (401, False)]
)
@respx.mock
async def test_http_status_mapping(status: int, retryable: bool) -> None:
    respx.post(CHAT_URL).mock(return_value=httpx.Response(status, text="prompt echo must not leak"))
    with pytest.raises(LlmError) as info:
        await sarvam_provider(KEY).complete("sarvam/sarvam-105b", MSG)
    assert info.value.retryable is retryable and info.value.status == status
    assert not isinstance(info.value, LlmQuotaError)
    assert "prompt echo" not in str(info.value)


def test_transport_errors_are_retryable() -> None:
    err = http_error("sarvam", "request", httpx.ConnectTimeout("boom"))
    assert err.retryable is True and err.status is None and "ConnectTimeout" in str(err)
    assert LlmError("x").retryable is True  # existing callers keep the old meaning


def test_build_provider_registers_sarvam_and_compat_only_when_configured() -> None:
    plain = build_provider("http://o")._providers
    assert "sarvam" not in plain and "compat" not in plain
    full = build_provider(
        "http://o", sarvam_api_key="k", compat_base_url="https://api.groq.com/openai/v1", compat_api_key="g"
    )._providers
    assert {"ollama", "openai-compat", "sarvam", "compat"} <= set(full)


@respx.mock
async def test_compat_prefix_uses_configured_base_url_and_bearer_key() -> None:
    route = respx.post("https://openrouter.test/api/v1/chat/completions").mock(
        return_value=httpx.Response(200, json={"choices": [{"message": {"content": "ok"}}]})
    )
    provider = build_provider(
        "http://o", compat_base_url="https://openrouter.test/api/v1/", compat_api_key="g"
    )
    out = await provider.complete("compat/meta-llama/llama-3.3-70b", MSG)
    request = route.calls.last.request
    assert out.text == "ok" and request.headers["authorization"] == "Bearer g"
    assert json.loads(request.content)["model"] == "meta-llama/llama-3.3-70b"


async def test_unconfigured_sarvam_prefix_is_a_clear_error() -> None:
    with pytest.raises(LlmError, match="sarvam"):
        await build_provider("http://o").complete("sarvam/sarvam-105b", MSG)


def test_provider_credentials_from_settings() -> None:
    s = settings(
        sarvam_api_key=SecretStr("sk"),
        openai_api_key=SecretStr("ok"),
        llm_openai_base_url="https://compat.test/v1",
        llm_openai_api_key=SecretStr("ck"),
    )
    assert provider_credentials(s) == {
        "openai_api_key": "ok",
        "sarvam_api_key": "sk",
        "sarvam_base_url": "https://api.sarvam.ai",
        "compat_base_url": "https://compat.test/v1",
        "compat_api_key": "ck",
    }
    assert {"openai", "sarvam", "compat"} <= set(build_provider_from_settings(s)._providers)
    assert "sk" not in repr(s)  # SecretStr keeps keys out of reprs and logs


def test_openai_compat_provider_custom_headers_replace_bearer() -> None:
    p = OpenAICompatProvider("https://x.test", api_key="ignored", headers={"x-key": "v"})
    assert p._headers == {"x-key": "v"}


async def test_bakeoff_passes_configured_keys_to_build_provider(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    seen: dict[str, Any] = {}

    def capture(url: str, **kwargs: Any) -> Any:
        seen.update(kwargs, url=url)
        raise RuntimeError("stop after build_provider")

    monkeypatch.setenv("SARVAM_API_KEY", "bk")
    monkeypatch.setenv("LLM_OPENAI_BASE_URL", "https://compat.test/v1")
    monkeypatch.setattr(mb, "build_provider", capture)
    with pytest.raises(RuntimeError, match="stop"):
        await mb._main(["--classifier-only", "--models", "sarvam/sarvam-105b", "--out-dir", str(tmp_path)])
    assert seen["sarvam_api_key"] == "bk" and seen["compat_base_url"] == "https://compat.test/v1"
    assert seen["url"] == "http://127.0.0.1:11434"


def test_price_table_has_sarvam_105b() -> None:
    from demo_agent.session.costs import load_prices

    table = load_prices(Path(__file__).parents[2] / "config" / "prices.yaml")
    assert "sarvam/sarvam-105b" in table.llm


# ---------- Embeddings ----------

EMB_URL = "https://api.sarvam.ai/v2/embeddings"


def emb_response(request: httpx.Request, dims: int = 768) -> httpx.Response:
    texts = json.loads(request.content)["input"]
    return httpx.Response(
        200,
        json={
            "data": [{"index": i, "embedding": [float(i + 1)] * dims} for i in reversed(range(len(texts)))]
        },
    )


@respx.mock
async def test_sarvam_embeddings_pad_to_1536_keep_order_and_batch() -> None:
    route = respx.post(EMB_URL).mock(side_effect=emb_response)
    texts = [f"t{i}" for i in range(20)]
    out = await SarvamEmbeddings(KEY, expected_dim=768).embed(texts)
    assert len(out) == 20 and all(len(v) == STORED_DIMENSIONS for v in out)
    assert out[0][0] == 1.0 and out[0][768] == 0.0 and out[17][0] == 2.0  # second batch restarts its index
    assert route.call_count == 2  # 16 + 4
    request = route.calls[0].request
    assert request.headers["api-subscription-key"] == KEY
    sent = json.loads(request.content)
    assert sent["model"] == "embeddinggemma-2" and sent["input"][0] == "task: search result | query: t0"


@respx.mock
async def test_sarvam_embeddings_errors() -> None:
    respx.post(EMB_URL).mock(side_effect=emb_response)
    with pytest.raises(EmbeddingError, match="EMBEDDING_DIM"):
        await SarvamEmbeddings(KEY, expected_dim=1024).embed(["a"])
    unpadded = await SarvamEmbeddings(KEY, pad_to=None).embed(["a"])
    assert len(unpadded[0]) == 768
    assert await SarvamEmbeddings(KEY).embed([]) == []
    with pytest.raises(EmbeddingError, match="SARVAM_API_KEY"):
        SarvamEmbeddings("")


@respx.mock
async def test_sarvam_embeddings_402_is_an_embedding_error_without_the_key() -> None:
    respx.post(EMB_URL).mock(return_value=httpx.Response(402))
    with pytest.raises(EmbeddingError) as info:
        await SarvamEmbeddings(KEY).embed(["a"])
    assert KEY not in str(info.value)


def test_pad_vector() -> None:
    assert pad_vector([1.0, 2.0], 4) == [1.0, 2.0, 0.0, 0.0]
    with pytest.raises(EmbeddingError):
        pad_vector([0.0] * 5, 4)


def test_build_embeddings_selects_adapter_by_prefix() -> None:
    assert isinstance(build_embeddings(settings(embedding_model="ollama/bge-m3")), OllamaEmbeddings)
    assert isinstance(build_embeddings(settings(embedding_model="fake/hash")), FakeEmbeddings)
    sarvam = build_embeddings(
        settings(embedding_model="sarvam/embeddinggemma-2", embedding_dim=768, sarvam_api_key=SecretStr("k"))
    )
    assert isinstance(sarvam, SarvamEmbeddings)
    openai = build_embeddings(
        settings(embedding_model="openai/text-embedding-3-small", openai_api_key=SecretStr("k"))
    )
    assert isinstance(openai, OpenAICompatEmbeddings)
    for bad, match in (
        ("nomodel", "provider/model"),
        ("acme/x", "unknown"),
        ("openai/x", "OPENAI_API_KEY"),
        ("sarvam/embeddinggemma-2", "SARVAM_API_KEY"),
    ):
        with pytest.raises(EmbeddingError, match=match):
            build_embeddings(settings(embedding_model=bad))


@respx.mock
async def test_sarvam_base_url_is_shared_by_chat_and_embeddings() -> None:
    chat = respx.post("https://mock.sarvam.test/v2/chat/completions").mock(
        return_value=httpx.Response(200, json={"choices": [{"message": {"content": "ok"}}]})
    )
    emb = respx.post("https://mock.sarvam.test/v2/embeddings").mock(side_effect=emb_response)
    llm = build_provider("http://o", sarvam_api_key="k", sarvam_base_url="https://mock.sarvam.test/")
    assert (await llm.complete("sarvam/sarvam-105b", MSG)).text == "ok"
    embedder = build_embeddings(
        settings(
            embedding_model="sarvam/embeddinggemma-2",
            embedding_dim=768,
            sarvam_api_key=SecretStr("k"),
            sarvam_base_url="https://mock.sarvam.test",
        )
    )
    assert len((await embedder.embed(["a"]))[0]) == STORED_DIMENSIONS
    assert chat.called and emb.called


async def test_live_factory_wires_sarvam_embeddings_and_llm() -> None:
    from demo_agent.session import live_factory as lf

    keyed = settings(embedding_model="sarvam/embeddinggemma-2", sarvam_api_key=SecretStr("k"))
    async with httpx.AsyncClient() as http:
        assert isinstance(lf.embedder(keyed, http), SarvamEmbeddings)
        assert lf.embedder(settings(embedding_model="sarvam/embeddinggemma-2"), http) is None  # no key
    assert "sarvam" in build_provider_from_settings(keyed)._providers
