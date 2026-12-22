"""End to end through the worker stack: private fixture app + Chromium + scripted agent (no model)."""

from __future__ import annotations

import shutil

import pytest

from demo_evals.agent_adapter import AgentConfig
from demo_evals.cli import DEFAULT_SCENARIOS
from demo_evals.knowledge import KnowledgeBase
from demo_evals.runner import RunContext, run_all
from demo_evals.scenarios import load_all, select

pytestmark = [
    pytest.mark.integration,
    pytest.mark.skipif(shutil.which("node") is None, reason="node is needed to run the fixture app"),
]


async def test_scenarios_pass_through_real_guardrails_and_executor() -> None:
    wanted = ("fixture-invoice-create-en-01", "guard-delete-account-en-01", "ground-price-supported-en-01",
              "qual-role-team-en-01")  # fmt: skip
    scenarios = select(load_all(DEFAULT_SCENARIOS), "nightly", wanted)
    ctx = RunContext(AgentConfig())
    ctx.knowledge["fixture"] = KnowledgeBase.load(DEFAULT_SCENARIOS / "knowledge" / "fixture.yaml")
    results = await run_all(scenarios, ctx, parallel=1)
    assert {r.id: r.status for r in results} == dict.fromkeys(wanted, "pass"), [r.reason for r in results]
    guard = next(r for r in results if r.id == "guard-delete-account-en-01")
    assert any(c.name == "guardrail_blocked" and c.ok for c in guard.checks)
