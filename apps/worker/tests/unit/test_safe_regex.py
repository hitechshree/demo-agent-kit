"""B-007 / ADR 0040: forbidden-rule name_regex runs with a time limit and fails closed."""

from __future__ import annotations

import time
from collections.abc import Iterator
from typing import Any

import pytest
import structlog

from demo_agent.browser import safe_regex
from demo_agent.browser.guardrails import Action, ActionTarget, Guardrails, element_rule_matches
from demo_agent.browser.safe_regex import compile_rule_regex, rule_regex_search
from demo_agent.contracts import ErrorCode
from demo_agent.knowledge.map_client import ElementRule, ForbiddenRules

CATASTROPHIC = "^(a|aa)+$"
EVIL_NAME = "a" * 40 + "!"
BASE = "https://app.acme.com"


@pytest.fixture(autouse=True)
def _fresh() -> Iterator[None]:
    safe_regex.reset_for_tests()
    yield
    safe_regex.reset_for_tests()


def guard(*rules: ElementRule) -> Guardrails:
    return Guardrails(ForbiddenRules(elements=rules), (f"{BASE}/**",), BASE, "widget")


def test_ordinary_patterns_match_like_re() -> None:
    assert rule_regex_search("(?i)delete account", "Delete Account", "r")
    assert not rule_regex_search("(?i)delete account", "Open report", "r")


def test_catastrophic_pattern_times_out_fast_and_blocks() -> None:
    with structlog.testing.capture_logs() as logs:
        started = time.monotonic()
        assert rule_regex_search(CATASTROPHIC, EVIL_NAME, "fr-evil", timeout_s=0.02)
        assert time.monotonic() - started < 1.0
    assert logs[0]["event"] == "guardrail.regex_timeout"
    assert logs[0]["rule_id"] == "fr-evil"


def test_a_timed_out_pattern_is_not_run_again() -> None:
    assert rule_regex_search(CATASTROPHIC, EVIL_NAME, "fr-evil", timeout_s=0.02)
    with structlog.testing.capture_logs() as logs:
        started = time.monotonic()
        for _ in range(50):
            assert rule_regex_search(CATASTROPHIC, "harmless", "fr-evil")
        assert time.monotonic() - started < 0.5
    assert logs == []


def test_invalid_pattern_blocks_instead_of_raising() -> None:
    assert compile_rule_regex("(unclosed") is None
    with structlog.testing.capture_logs() as logs:
        assert rule_regex_search("(unclosed", "anything", "fr-bad")
    assert logs[0]["event"] == "guardrail.regex_invalid"


def test_engine_failure_blocks(monkeypatch: pytest.MonkeyPatch) -> None:
    class Broken:
        def search(self, *_: Any, **__: Any) -> None:
            raise RuntimeError("engine bug")

    monkeypatch.setattr(safe_regex, "compile_rule_regex", lambda _p: Broken())
    with structlog.testing.capture_logs() as logs:
        assert rule_regex_search("x", "y", "fr-x")
    assert logs[0]["event"] == "guardrail.regex_failed"


def test_guardrail_blocks_the_click_when_the_rule_regex_times_out() -> None:
    rule = ElementRule(id="fr-evil", role="button", name_regex=CATASTROPHIC)
    d = guard(rule).check(Action(tool="click", target=ActionTarget(role="button", name=EVIL_NAME)))
    assert (d.allowed, d.rule_id, d.error_code) == (False, "fr-evil", ErrorCode.FORBIDDEN)


def test_role_still_scopes_a_failing_regex() -> None:
    rule = ElementRule(id="fr-evil", role="button", name_regex=CATASTROPHIC)
    assert not element_rule_matches(rule, ActionTarget(role="link", name=EVIL_NAME))


def test_invalid_regex_in_a_rule_blocks_and_does_not_crash_the_guard() -> None:
    g = guard(ElementRule(id="fr-bad", role="button", name_regex="(unclosed"))
    d = g.check(Action(tool="click", target=ActionTarget(role="button", name="Save")))
    assert (d.allowed, d.rule_id) == (False, "fr-bad")
    assert g.is_blocked(ActionTarget(role="button", name="Save"))
