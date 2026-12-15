from __future__ import annotations

from typing import Any

import pytest

from demo_agent import contracts as c
from demo_agent.agent.playbooks import (
    MATCH_THRESHOLD,
    TRIGGER_BOOST,
    Expect,
    Playbook,
    PlaybookMatcher,
    PlaybookRunner,
    expectation_met,
    fill_params,
    find_element,
)
from demo_agent.providers.embeddings import FakeEmbeddings
from demo_agent.providers.llm import FakeLlmProvider, LlmResponse, ToolCall, ToolSpec
from tests.unit.brain_fakes import FakeBrowser, built, element, result

SEARCH = Playbook.model_validate(
    {
        "id": "pb-search",
        "intent": "Find a customer",
        "trigger_phrases": ["find a customer", "look up a customer"],
        "steps": [
            {"tool": "navigate", "args": {"page_key": "customers.list"}, "narration": "Opening customers.",
             "expect": {"url_glob": "/customers"}},
            {"tool": "type_text", "args": {"target": {"role": "searchbox", "name": "Search customers"},
                                           "text": "{{name}}"},
             "narration": "Searching {{name}}.", "expect": {"element": {"role": "link", "name": "{{name}}"}}},
        ],
        "success_check": {"url_glob": "/customers"},
    }
)  # fmt: skip
REPORT = Playbook(id="pb-report", intent="Show revenue by rep report", trigger_phrases=("revenue by rep",))
LIST = built("http://app.test/customers", element(1, "searchbox", "Search customers"))
HOME = built("http://app.test/", element(1, "link", "Customers"))


class Events:
    def __init__(self) -> None:
        self.items: list[tuple[str, dict[str, Any]]] = []

    def __call__(self, name: str, payload: dict[str, Any]) -> None:
        self.items.append((name, payload))

    def names(self) -> list[str]:
        return [n for n, _ in self.items]


# ---------------------------------------------------------------- matching


async def test_match_exact_intent_scores_above_threshold() -> None:
    matcher = PlaybookMatcher([SEARCH, REPORT], FakeEmbeddings())
    match = await matcher.match("Find a customer")
    assert match is not None and match.playbook.id == "pb-search"
    assert match.score >= MATCH_THRESHOLD


async def test_match_unrelated_utterance_returns_none() -> None:
    matcher = PlaybookMatcher([SEARCH, REPORT], FakeEmbeddings())
    assert await matcher.match("What is the weather like today") is None
    assert await matcher.match("   ") is None


async def test_trigger_phrase_adds_boost() -> None:
    embedder = FakeEmbeddings()
    text = "please show revenue by rep now"
    with_trigger = await PlaybookMatcher([REPORT], embedder, threshold=0.0).match(text)
    no_trigger_pb = REPORT.model_copy(update={"trigger_phrases": ()})
    without = await PlaybookMatcher([no_trigger_pb], embedder, threshold=0.0).match(text)
    assert with_trigger is not None and without is not None
    assert with_trigger.score == pytest.approx(without.score + TRIGGER_BOOST)
    assert (
        await PlaybookMatcher([no_trigger_pb], embedder, threshold=without.score + 0.01).match(text) is None
    )
    assert await PlaybookMatcher([REPORT], embedder, threshold=without.score + 0.01).match(text) is not None


async def test_intents_embedded_once_per_session() -> None:
    embedder = FakeEmbeddings()
    matcher = PlaybookMatcher([SEARCH], embedder)
    await matcher.match("find a customer")
    await matcher.match("find a customer")
    assert embedder.calls == 3  # intents once, then one call per utterance


async def test_embedding_failure_means_no_match() -> None:
    class Broken:
        async def embed(self, texts: Any) -> list[list[float]]:
            raise RuntimeError("down")

    assert await PlaybookMatcher([SEARCH], Broken()).match("find a customer") is None


async def test_no_playbooks_never_matches() -> None:
    assert await PlaybookMatcher([], FakeEmbeddings()).match("find a customer") is None


def test_by_id() -> None:
    matcher = PlaybookMatcher([SEARCH], FakeEmbeddings())
    assert matcher.by_id("pb-search") is SEARCH and matcher.by_id("x") is None
    assert matcher.playbooks == (SEARCH,)


# ---------------------------------------------------------------- helpers


def test_fill_params_replaces_nested_placeholders() -> None:
    out = fill_params({"a": "hi {{name}}", "b": ["{{name}}", 3], "c": 1}, {"name": "Acme"})
    assert out == {"a": "hi Acme", "b": ["Acme", 3], "c": 1}


def test_find_element_exact_then_partial_and_state() -> None:
    screen = built("http://x/", element(1, "tab", "By rep plus"), element(2, "tab", "By rep", ("selected",)))
    assert find_element(screen, "tab", "by rep") == 2
    assert find_element(screen, "tab", "plus") == 1
    assert find_element(screen, "tab", "By rep", "selected") == 2
    assert find_element(screen, "tab", "By rep plus", "selected") is None
    assert find_element(screen, "link", "By rep") is None


def test_expectation_checks_url_glob_and_element() -> None:
    assert expectation_met(LIST, None)
    assert expectation_met(LIST, Expect(url_glob="/customers"))
    assert not expectation_met(HOME, Expect(url_glob="/customers"))
    assert expectation_met(LIST, Expect.model_validate({"element": {"role": "searchbox", "name": "Search"}}))
    assert not expectation_met(LIST, Expect.model_validate({"element": {"role": "link", "name": "Acme"}}))
    assert expectation_met(LIST, Expect())


# ---------------------------------------------------------------- running


def _search_flow(tool: str, args: dict[str, Any], b: FakeBrowser) -> c.ToolResult:
    if tool == "navigate":
        b.screen = LIST
    elif tool == "type_text":
        b.screen = built("http://app.test/customers", element(1, "searchbox", "Search customers"),
                         element(2, "link", "Acme"))  # fmt: skip
    return result()


async def test_run_success_resolves_targets_and_narrates() -> None:
    browser = FakeBrowser(HOME, _search_flow)
    events = Events()
    spoken: list[str] = []

    async def narrate(text: str) -> None:
        spoken.append(text)

    runner = PlaybookRunner(browser, events, narrate=narrate)
    outcome = await runner.run(SEARCH, {"name": "Acme"})
    assert outcome.ok and outcome.steps_done == 2 and outcome.failed_step is None
    assert browser.executed == [
        ("navigate", {"page_key": "customers.list"}),
        ("type_text", {"text": "Acme", "element_id": 1}),
    ]
    assert spoken == ["Opening customers.", "Searching Acme."]
    assert events.names() == ["playbook.started", "playbook.step", "playbook.step", "playbook.finished"]
    assert events.items[-1][1]["ok"] is True


async def test_missing_target_without_recovery_fails_with_reason() -> None:
    browser = FakeBrowser(HOME)  # navigate does not change the screen
    events = Events()
    outcome = await PlaybookRunner(browser, events).run(SEARCH, {"name": "Acme"})
    assert not outcome.ok and outcome.failed_step == 0
    assert outcome.reason == "expected screen not reached"
    assert "failed at step 0" in outcome.summary


async def test_guardrail_refusal_is_final_no_recovery() -> None:
    browser = FakeBrowser(HOME, lambda *_: result(False, c.ErrorCode.FORBIDDEN))
    llm = FakeLlmProvider(script=[])
    runner = PlaybookRunner(browser, Events(), llm=llm, fast_model="f/m",
                            recovery_tools=(ToolSpec("click", "", {}),))  # fmt: skip
    outcome = await runner.run(SEARCH, {"name": "Acme"})
    assert not outcome.ok and outcome.reason == "FORBIDDEN"
    assert llm.requests == [] and runner.recoveries == 0


async def test_recovery_call_completes_step() -> None:
    def flow(tool: str, args: dict[str, Any], b: FakeBrowser) -> c.ToolResult:
        if tool == "click":  # the recovery: open the customers link
            b.screen = LIST
        return result()

    browser = FakeBrowser(HOME, flow)
    llm = FakeLlmProvider(script=[LlmResponse("", (ToolCall("1", "click", {"element_id": 1}),), "f/m")])
    tools = (ToolSpec("click", "", {}), ToolSpec("navigate", "", {}))
    one_step = Playbook(id="p", intent="i", steps=SEARCH.steps[:1], success_check=None)
    runner = PlaybookRunner(browser, Events(), llm=llm, fast_model="f/m", recovery_tools=tools)
    outcome = await runner.run(one_step)
    assert outcome.ok and runner.recoveries == 1
    prompt = llm.requests[0][1][0].content
    assert "Opening customers." in prompt and "<untrusted_screen>" in prompt
    assert browser.executed[-1] == ("click", {"element_id": 1})


async def test_recovery_limited_to_two_attempts() -> None:
    browser = FakeBrowser(HOME)
    llm = FakeLlmProvider(script=[LlmResponse("", (ToolCall("1", "click", {"element_id": 1}),), "f/m")] * 3)
    one_step = Playbook(id="p", intent="i", steps=SEARCH.steps[:1])
    runner = PlaybookRunner(
        browser, Events(), llm=llm, fast_model="f/m", recovery_tools=(ToolSpec("click", "", {}),)
    )
    outcome = await runner.run(one_step)
    assert not outcome.ok and runner.recoveries == 2


@pytest.mark.parametrize(
    "response",
    [
        LlmResponse("I cannot", (), "f/m"),
        LlmResponse("", (ToolCall("1", "end_session", {"reason": "x"}),), "f/m"),
    ],
)
async def test_recovery_without_allowed_tool_call_stops(response: LlmResponse) -> None:
    browser = FakeBrowser(HOME)
    llm = FakeLlmProvider(script=[response])
    one_step = Playbook(id="p", intent="i", steps=SEARCH.steps[:1])
    runner = PlaybookRunner(
        browser, Events(), llm=llm, fast_model="f/m", recovery_tools=(ToolSpec("click", "", {}),)
    )
    assert not (await runner.run(one_step)).ok
    assert len(llm.requests) == 1


async def test_recovery_llm_error_is_not_raised() -> None:
    class Down(FakeLlmProvider):
        async def complete(self, *a: Any, **k: Any) -> LlmResponse:
            raise RuntimeError("down")

    one_step = Playbook(id="p", intent="i", steps=SEARCH.steps[:1])
    runner = PlaybookRunner(FakeBrowser(HOME), Events(), llm=Down(script=[]), fast_model="f/m",
                            recovery_tools=(ToolSpec("click", "", {}),))  # fmt: skip
    assert not (await runner.run(one_step)).ok


async def test_success_check_failure_fails_playbook() -> None:
    pb = Playbook(id="p", intent="i", steps=(), success_check=Expect(url_glob="/reports/**"))
    outcome = await PlaybookRunner(FakeBrowser(HOME), Events()).run(pb)
    assert not outcome.ok and outcome.reason == "success check failed"


def test_session_context_playbook_converts_to_runnable_form() -> None:
    from uuid import uuid4

    from demo_agent.session.context import PlaybookInfo

    info = PlaybookInfo.model_validate(
        {"id": str(uuid4()), "intent": "Find a customer", "trigger_phrases": ["find a customer"],
         "steps": [{"tool": "navigate", "args": {"page_key": "customers.list"},
                    "expect": {"url_glob": "/customers"}}],
         "success_check": {"url_glob": "/customers"}, "version": 3}
    )  # fmt: skip
    pb = info.to_playbook()
    assert pb.id == str(info.id) and pb.version == 3 and pb.steps[0].tool == "navigate"
    assert pb.success_check is not None and pb.success_check.url_glob == "/customers"
    legacy = PlaybookInfo.model_validate({"id": str(uuid4()), "intent": "x"})
    assert legacy.to_playbook().steps == ()


# ------------------------------------------------------------------ review regressions


def test_check_params_requires_exactly_the_placeholders() -> None:
    from demo_agent.agent.playbooks import check_params, placeholders

    pb = Playbook.model_validate(
        {"id": "p", "intent": "find", "steps": [{"tool": "type_text", "args": {"text": "{{name}}"}}]}
    )
    assert placeholders(pb) == frozenset({"name"})
    assert check_params(pb, {}) == "missing parameters: name"
    assert check_params(pb, {"name": "Acme", "x": "1"}) == "unknown parameters: x"
    assert check_params(pb, {"name": "a" * 201}) != ""
    assert check_params(pb, {"name": "Acme"}) == ""
    strict = pb.model_copy(
        update={"params_schema": {"type": "object", "properties": {"name": {"maxLength": 3}}}}
    )
    assert check_params(strict, {"name": "Acme"}).startswith("parameters invalid")


async def test_missing_params_fail_before_any_action() -> None:
    from demo_agent.agent.playbooks import PlaybookRunner

    pb = Playbook.model_validate(
        {"id": "p", "intent": "find", "steps": [{"tool": "type_text", "args": {"text": "{{name}}"}}]}
    )
    browser = FakeBrowser(built("/"))
    res = await PlaybookRunner(browser, lambda e, p: None).run(pb)
    assert not res.ok and "missing parameters" in res.reason
    assert browser.executed == []


def test_recovery_tools_limited_to_browser_tools() -> None:
    from demo_agent.agent.playbooks import PlaybookRunner
    from demo_agent.providers.llm import ToolSpec

    specs = [
        ToolSpec(name=n, description="", parameters={}) for n in ("click", "end_session", "book_meeting")
    ]
    runner = PlaybookRunner(FakeBrowser(built("/")), lambda e, p: None, recovery_tools=specs)
    assert [t.name for t in runner.recovery_tools] == ["click"]
