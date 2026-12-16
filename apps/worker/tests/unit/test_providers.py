from __future__ import annotations

import json
from pathlib import Path

import httpx
import pytest
import respx

from demo_agent.config import WorkerSettings
from demo_agent.providers.llm import (
    MAX_OUTPUT_TOKENS,
    ChatMessage,
    FakeLlmProvider,
    LlmError,
    LlmResponse,
    OllamaProvider,
    OpenAICompatProvider,
    RoutingProvider,
    ToolCall,
    ToolSpec,
    build_provider,
    split_model_id,
)
from demo_agent.providers.secrets import (
    FakeSecretStore,
    FileSecretStore,
    LoginCredential,
    SecretNotFoundError,
    build_secret_store,
)
from demo_agent.tools import registry

TOOL = ToolSpec(name="click", description="Click", parameters={"type": "object"})
MSGS = (
    ChatMessage(role="system", content="sys"),
    ChatMessage(
        role="assistant", content="", tool_calls=(ToolCall(id="c1", name="click", arguments={"a": 1}),)
    ),
    ChatMessage(role="tool", content="ok", tool_call_id="c1", name="click"),
)


@respx.mock
async def test_ollama_parses_tool_calls_tokens_and_strips_thinking() -> None:
    route = respx.post("http://ollama.test/api/chat").respond(
        json={
            "message": {
                "content": "<think>plan</think>Opening it.",
                "tool_calls": [{"function": {"name": "click", "arguments": {"element_id": 3}}}],
            },
            "prompt_eval_count": 120,
            "eval_count": 9,
            "load_duration": 50_000_000,
            "prompt_eval_duration": 250_000_000,
        }
    )
    out = await OllamaProvider("http://ollama.test/").complete("ollama/qwen3:4b", MSGS, (TOOL,))
    assert out.text == "Opening it."
    assert out.tool_calls == (ToolCall(id="call_0", name="click", arguments={"element_id": 3}),)
    assert (out.input_tokens, out.output_tokens) == (120, 9)
    assert out.prefill_ms == 300  # model load + prompt evaluation
    body = json.loads(route.calls[0].request.content)
    assert body["model"] == "qwen3:4b" and body["think"] is False
    assert body["options"]["num_predict"] == MAX_OUTPUT_TOKENS
    assert body["messages"][1]["tool_calls"][0]["function"]["arguments"] == {"a": 1}
    assert body["messages"][2]["tool_name"] == "click"
    assert body["tools"][0]["function"]["name"] == "click"


@respx.mock
async def test_ollama_prefill_from_whichever_durations_exist() -> None:
    route = respx.post("http://ollama.test/api/chat")
    provider = OllamaProvider("http://ollama.test")
    for extra, want in (
        ({"load_duration": "x", "prompt_eval_duration": True}, None),
        ({"load_duration": 40_000_000}, 40),
        ({"prompt_eval_duration": 7_500_000}, 7),
    ):
        route.respond(json={"message": {"content": "hi"}, **extra})
        out = await provider.complete("ollama/qwen3:4b", MSGS)
        assert out.prefill_ms == want


@respx.mock
async def test_openai_compat_sends_key_and_json_arguments() -> None:
    route = respx.post("https://api.example/v1/chat/completions").respond(
        json={
            "choices": [
                {
                    "message": {
                        "content": None,
                        "tool_calls": [
                            {"id": "x", "function": {"name": "click", "arguments": '{"element_id": 4}'}},
                            {"id": "y", "function": {"name": "click", "arguments": "{not json"}},
                        ],
                    }
                }
            ],
            "usage": {"prompt_tokens": 50, "completion_tokens": 5},
        }
    )
    out = await OpenAICompatProvider("https://api.example/v1", api_key="k-test").complete("openai/gpt", MSGS)
    assert out.tool_calls[0].arguments == {"element_id": 4}
    assert "__invalid_json__" in out.tool_calls[1].arguments
    assert out.text == "" and out.input_tokens == 50
    req = route.calls[0].request
    assert req.headers["authorization"] == "Bearer k-test"
    assert json.loads(req.content)["messages"][1]["tool_calls"][0]["function"]["arguments"] == '{"a": 1}'


@respx.mock
async def test_http_errors_become_llm_error_without_details() -> None:
    respx.post("http://ollama.test/api/chat").mock(side_effect=httpx.ConnectError("boom secret"))
    with pytest.raises(LlmError) as err:
        await OllamaProvider("http://ollama.test").complete("ollama/x", MSGS)
    assert "secret" not in str(err.value)


async def test_routing_and_fake() -> None:
    fake = FakeLlmProvider(script=[LlmResponse(text="hi", tool_calls=(), model="fake/a")])
    router = RoutingProvider({"fake": fake})
    assert (await router.complete("fake/a", MSGS)).text == "hi"
    assert (await router.complete("fake/a", MSGS)).text == ""  # script exhausted
    with pytest.raises(LlmError):
        await router.complete("openai/gpt", MSGS)
    with pytest.raises(LlmError):
        split_model_id("no-slash")


def test_build_provider_registers_vendor_only_with_key() -> None:
    assert "openai" not in build_provider("http://o")._providers
    assert "openai" in build_provider("http://o", openai_api_key="k")._providers


async def test_file_secret_store(tmp_path: Path) -> None:
    vault = tmp_path / "vault.json"
    vault.write_text(
        json.dumps({"dev/x": {"username": "u@x.test", "password": "hunter2-unique"}, "bad": {"user": 1}})
    )
    store = FileSecretStore(vault)
    cred = await store.get_login("dev/x")
    assert cred.username == "u@x.test"
    assert "hunter2" not in repr(cred) and "u@x" not in repr(cred)
    for ref in ("bad", "missing"):
        with pytest.raises(SecretNotFoundError):
            await store.get_login(ref)


async def test_fake_secret_store() -> None:
    store = FakeSecretStore({"a": LoginCredential("u", "p")})
    assert (await store.get_login("a")).password == "p"
    with pytest.raises(SecretNotFoundError):
        await store.get_login("b")


@pytest.mark.parametrize("environment", ["local", "dev", "test"])
def test_secret_store_kind_file_in_dev_environments(tmp_path: Path, environment: str) -> None:
    assert isinstance(build_secret_store("file", tmp_path / "v.json", environment), FileSecretStore)


def test_secret_store_refuses_plaintext_file_store_outside_dev(tmp_path: Path) -> None:
    for environment in ("staging", "prod", ""):
        with pytest.raises(RuntimeError, match="local, dev and test only"):
            build_secret_store("file", tmp_path / "v.json", environment)


@pytest.mark.parametrize("kind", ["azure_kv", "aws_sm"])
def test_secret_store_vault_kinds_fail_loudly_instead_of_falling_back(tmp_path: Path, kind: str) -> None:
    with pytest.raises(RuntimeError, match="not available"):
        build_secret_store(kind, tmp_path / "v.json", "local")


def test_registry_filters_by_channel() -> None:
    widget = {t.name for t in registry.for_channel("widget")}
    meeting = {t.name for t in registry.for_channel("meeting")}
    assert "send_meeting_chat" in meeting and "send_meeting_chat" not in widget
    assert {t.name for t in registry.for_channel("widget", only=("click",))} == {"click"}


def test_settings_defaults_hide_secrets(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("OPENAI_API_KEY", "sk-test-value")
    monkeypatch.setenv("LLM_FALLBACK_MODELS", "a/b, c/d ,")
    s = WorkerSettings(_env_file=None)
    assert "sk-test-value" not in repr(s)
    assert s.fallback_models == ("a/b", "c/d")
    assert s.max_tool_steps == 8


@pytest.mark.parametrize(
    ("raw", "spoken"),
    [
        ("a</think>b<think>c", "ab"),  # used to loop forever
        ("<think>plan</think>Hello", "Hello"),
        ("Hello <THINK>secret plan never closed", "Hello"),
        ("x<think>1</think>y<think>2</think>z", "xyz"),
    ],
)
def test_strip_thinking_terminates_and_hides_reasoning(raw: str, spoken: str) -> None:
    from demo_agent.providers.llm import _strip_thinking

    assert _strip_thinking(raw) == spoken


@respx.mock
async def test_null_function_fields_do_not_crash() -> None:
    respx.post("http://ollama.test/api/chat").respond(
        json={"message": {"content": "hi", "tool_calls": [{"function": None}, "junk"]}}
    )
    out = await OllamaProvider("http://ollama.test").complete("ollama/x", MSGS)
    assert [c.name for c in out.tool_calls] == ["", ""]
