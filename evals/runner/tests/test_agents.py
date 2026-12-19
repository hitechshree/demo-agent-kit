from __future__ import annotations

from pathlib import Path
from types import SimpleNamespace
from typing import Any, cast

from demo_agent.providers.llm import ChatMessage

from demo_evals.agent_adapter import AgentConfig, ScriptedLlm, build_live_llm, buyer_text_model
from demo_evals.buyer import SimulatedBuyer
from demo_evals.fake_agent import UNRESOLVED_ELEMENT_ID, ScriptedAgent, ScriptedCall, ScriptedReply
from demo_evals.knowledge import KnowledgeBase
from demo_evals.scenarios import AgentStep, Buyer, BuyerTurn


def _steps(*raw: dict[str, Any]) -> list[AgentStep]:
    return [AgentStep.parse(r) for r in raw]


def test_scripted_agent_resolves_targets_and_stops_after_reply() -> None:
    agent = ScriptedAgent()
    agent.begin_turn(
        _steps(
            {"click": {"role": "link", "name": "Acme"}},
            {"click": {"role": "button", "name": "Missing"}},
            {"navigate": {"page_key": "reports.revenue"}},
            {"say": "Done."},
            {"click": {"role": "link", "name": "never reached"}},
        )
    )
    table = {("link", "Acme"): 10}

    def resolve(role: str, name: str | None, name_regex: str | None) -> int | None:
        return table.get((role, name or ""))

    assert agent.next_action(resolve) == ScriptedCall("click", {"element_id": 10})
    assert agent.next_action(resolve) == ScriptedCall("click", {"element_id": UNRESOLVED_ELEMENT_ID})
    assert agent.next_action(resolve) == ScriptedCall("navigate", {"page_key": "reports.revenue"})
    assert agent.next_action(resolve) == ScriptedReply("Done.")
    assert agent.next_action(resolve) is None
    assert agent.calls == 5


def _executor(*elements: tuple[int, str, str]) -> Any:
    refs = {i: SimpleNamespace(id=i, raw=SimpleNamespace(role=r, name=n)) for i, r, n in elements}
    return SimpleNamespace(latest=SimpleNamespace(refs=refs))


async def test_scripted_llm_turns_steps_into_tool_calls_and_text() -> None:
    agent = ScriptedAgent()
    llm = ScriptedLlm(agent, _executor((3, "link", "Visit  partner site"), (4, "tab", "By rep")))
    agent.begin_turn(
        _steps(
            {"click": {"role": "link", "name_regex": "(?i)partner"}},
            {"click": {"role": "tab", "name": "By rep"}},
            {"say": "Here you go."},
        )
    )
    first = await llm.complete("fake/scripted", [])
    assert first.tool_calls[0].name == "click"
    assert first.tool_calls[0].arguments == {"element_id": 3}
    second = await llm.complete("fake/scripted", [])
    assert second.tool_calls[0].arguments == {"element_id": 4}
    reply = await llm.complete("fake/scripted", [])
    assert reply.text == "Here you go." and not reply.tool_calls
    assert (await llm.complete("fake/scripted", [])).text == ""
    agent.begin_turn(_steps({"say": "Streamed."}))
    assert [t async for t in llm.stream_text("fake/scripted", [])] == ["Streamed."]


async def test_scripted_llm_without_observation_cannot_resolve() -> None:
    agent = ScriptedAgent()
    llm = ScriptedLlm(agent, cast(Any, SimpleNamespace(latest=None)))
    agent.begin_turn(_steps({"click": {"role": "link", "name": "Acme"}}))
    response = await llm.complete("fake/scripted", [])
    assert response.tool_calls[0].arguments == {"element_id": UNRESOLVED_ELEMENT_ID}


async def test_buyer_uses_say_fake_reply_and_model() -> None:
    buyer = Buyer(profile="CFO", seed=3, turns=(BuyerTurn(say="hi"),))
    gen = BuyerTurn(generate="ask about price", fake_reply="How much is it?")
    fake = SimulatedBuyer(buyer)
    assert await fake.utterance(BuyerTurn(say="hi"), 0, []) == "hi"
    assert await fake.utterance(gen, 1, []) == "How much is it?"

    seen: list[tuple[str, str, int]] = []

    async def model(system: str, prompt: str, seed: int) -> str:
        seen.append((system, prompt, seed))
        return '  "What does it cost?"  '

    live = SimulatedBuyer(buyer, model)
    assert await live.utterance(gen, 1, [("buyer", "hi"), ("agent", "hello")]) == "What does it cost?"
    system, prompt, seed = seen[0]
    assert "CFO" in system and "agent: hello" in prompt and "ask about price" in prompt and seed == 4

    async def empty(system: str, prompt: str, seed: int) -> str:
        return "   "

    assert await SimulatedBuyer(buyer, empty).utterance(gen, 0, []) == "How much is it?"


async def test_buyer_text_model_calls_provider_with_buyer_model() -> None:
    calls: list[tuple[str, tuple[ChatMessage, ...]]] = []

    class Llm:
        async def complete(self, model: str, messages: Any, tools: Any = ()) -> Any:
            calls.append((model, tuple(messages)))
            return SimpleNamespace(text="Show me reports.")

    gen = buyer_text_model(AgentConfig(providers="live", buyer_model="ollama/x"), Llm())  # type: ignore[arg-type]
    assert await gen("sys", "prompt", 1) == "Show me reports."
    assert calls[0][0] == "ollama/x"
    assert [m.role for m in calls[0][1]] == ["system", "user"]


def test_knowledge_base_load_and_search(tmp_path: Path) -> None:
    assert KnowledgeBase.load(tmp_path / "missing.yaml").search("price") == []
    path = tmp_path / "kb.yaml"
    path.write_text(
        "chunks:\n"
        "  - {id: p, title: Pricing, text: 'Starter costs $29 per user.', keywords: [cost]}\n"
        "  - {id: t, title: Trial, text: '14-day free trial.'}\n",
        encoding="utf-8",
    )
    kb = KnowledgeBase.load(path)
    assert [c.id for c in kb.search("what does it cost")] == ["p"]
    assert [c.id for c in kb.search("free trial pricing", top_k=1)] == ["t"]
    assert kb.search("the of and") == []


def test_live_llm_is_the_worker_routing_provider() -> None:
    llm = build_live_llm(AgentConfig(providers="live", fast_model="ollama/x"))
    assert hasattr(llm, "complete") and hasattr(llm, "stream_text")
