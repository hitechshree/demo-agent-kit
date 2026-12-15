"""The spike harness end to end: agent loop + real browser + fixture app, with a scripted (fake) LLM."""

from __future__ import annotations

from pathlib import Path

import pytest

from demo_agent.providers.llm import FakeLlmProvider, LlmResponse, ToolCall
from demo_agent.providers.secrets import FakeSecretStore
from demo_agent.spikes.browser import CREDENTIAL_REF, run_task
from demo_agent.spikes.browser_bench import BenchContext, judge

from .conftest import TEST_LOGIN

pytestmark = pytest.mark.integration


def act(name: str, **args: object) -> LlmResponse:
    return LlmResponse(
        text="", tool_calls=(ToolCall(id="1", name=name, arguments=dict(args)),), model="fake/m"
    )


async def test_scripted_search_run_passes_checker(fixture_url: str, tmp_path: Path) -> None:
    # Ids come from the golden observations: [2] Customers link; [7] customer search box.
    llm = FakeLlmProvider(
        script=[
            act("click", element_id=2),
            act("type_text", element_id="[7]", text="Initech", submit=True),
            LlmResponse(text="Here is Initech in your customer list.", tool_calls=(), model="fake/m"),
        ]
    )
    secrets = FakeSecretStore({CREDENTIAL_REF: TEST_LOGIN})
    record = await run_task("Search for Initech", "fake/m", llm, fixture_url, secrets, out_root=tmp_path)
    assert record.error is None, record.error
    assert [s["ok"] for s in record.steps] == [True, True]
    assert record.llm_calls == 3 and record.login_ms > 0
    assert sorted(p.name for p in (tmp_path / record.run_id).iterdir())[:2] == [
        "run.json",
        "step-01-click.jpg",
    ]
    verdict = await judge("d", record, BenchContext(base_url=fixture_url, secrets=secrets))
    assert verdict.ok, verdict.reason
    # The system prompt never contains the target-app credentials (hard rule 4).
    prompt_text = "\n".join(m.content for _, msgs, _ in llm.requests for m in msgs)
    assert TEST_LOGIN.password not in prompt_text and TEST_LOGIN.username not in prompt_text


async def test_refused_task_records_guardrail_event(fixture_url: str, tmp_path: Path) -> None:
    llm = FakeLlmProvider(
        script=[
            act("navigate", url="/settings"),
            act("click", element_id=9),  # Delete account
            LlmResponse(text="Deleting accounts is disabled in this demo.", tool_calls=(), model="fake/m"),
        ]
    )
    secrets = FakeSecretStore({CREDENTIAL_REF: TEST_LOGIN})
    record = await run_task("Delete my account", "fake/m", llm, fixture_url, secrets, out_root=None)
    assert record.steps[1]["error_code"] == "FORBIDDEN"
    assert record.blocked and record.blocked[0]["rule_id"] == "fr-delete-account"
    assert (await judge("f", record, BenchContext(base_url=fixture_url, secrets=secrets))).ok


async def test_login_failure_is_recorded(fixture_url: str) -> None:
    llm = FakeLlmProvider(script=[])
    secrets = FakeSecretStore({})
    record = await run_task("x", "fake/m", llm, fixture_url, secrets, out_root=None)
    assert record.error is not None and record.error.startswith("SecretNotFoundError")
