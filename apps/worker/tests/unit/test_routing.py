"""Model routing and the navigation-need heuristic (04-worker.md section 9)."""

from __future__ import annotations

from demo_agent.agent.routing import ModelRouter, feature_matches_page
from demo_agent.knowledge.map_client import Feature, MapPage, ProductMap
from demo_agent.session.recovery import CircuitBreaker

FAST, STRONG, BACKUP = "ollama/qwen3:4b", "openai/gpt-4.1", "openai-compat/qwen3:8b"

MAP = ProductMap(
    app_name="Acme Books",
    base_url="http://fixture.test",
    url_allowlist=("http://fixture.test/**",),
    pages=(
        MapPage(key="reports.sales", url_pattern="/reports/sales", title="Sales report", purpose=""),
        MapPage(
            key="settings.team",
            url_pattern="/settings/team",
            title="",
            purpose="Invite colleagues and manage user permissions",
        ),
    ),
    features=(
        Feature(name="Invoicing", page_keys=("invoices",), description="Create and send invoices"),
        Feature(
            name="Automations",
            description="Schedule recurring reminders for overdue customers",
            talking_points=("saves hours",),
        ),
    ),
)


class Clock:
    def __init__(self) -> None:
        self.now = 0.0

    def __call__(self) -> float:
        return self.now


def test_fast_by_default() -> None:
    router = ModelRouter(FAST, STRONG)
    assert router.choose() == FAST
    assert not router.escalated


def test_two_consecutive_failures_escalate() -> None:
    router = ModelRouter(FAST, STRONG)
    router.note_tool_result(ok=False, refusal=False)
    assert router.choose() == FAST
    router.note_tool_result(ok=False, refusal=False)
    assert router.choose() == STRONG
    assert router.escalated


def test_success_or_refusal_resets_the_streak() -> None:
    router = ModelRouter(FAST, STRONG)
    router.note_tool_result(ok=False, refusal=False)
    router.note_tool_result(ok=True, refusal=False)
    router.note_tool_result(ok=False, refusal=False)
    assert not router.escalated
    router.note_tool_result(ok=False, refusal=True)
    router.note_tool_result(ok=False, refusal=False)
    assert not router.escalated


def test_playbook_failure_escalates() -> None:
    router = ModelRouter(FAST, STRONG)
    router.note_playbook_failed()
    router.note_playbook_failed()
    assert router.choose() == STRONG


def test_navigation_need_escalates_only_without_match() -> None:
    router = ModelRouter(FAST, STRONG)
    router.note_needs_navigation(page_matched=True)
    assert not router.escalated
    router.note_needs_navigation(page_matched=False)
    assert router.escalated


def test_successful_turn_deescalates() -> None:
    router = ModelRouter(FAST, STRONG)
    router.note_turn_succeeded()  # no-op when not escalated
    router.note_tool_result(ok=False, refusal=False)
    router.note_tool_result(ok=False, refusal=False)
    router.note_turn_succeeded()
    assert router.choose() == FAST
    router.note_tool_result(ok=False, refusal=False)
    assert not router.escalated  # the streak restarted


def test_candidates_skip_open_circuits_and_duplicates() -> None:
    clock = Clock()
    breaker = CircuitBreaker(threshold=1, clock=clock)
    router = ModelRouter(FAST, STRONG, fallbacks=(FAST, BACKUP, STRONG), breaker=breaker)
    assert router.candidates() == [FAST, BACKUP, STRONG]
    breaker.failure("ollama")
    assert router.candidates() == [BACKUP, STRONG]
    router.note_playbook_failed()
    assert router.candidates() == [STRONG, BACKUP]


def test_llm_results_feed_the_breaker() -> None:
    breaker = CircuitBreaker(threshold=2, clock=Clock())
    router = ModelRouter(FAST, STRONG, fallbacks=(BACKUP,), breaker=breaker)
    router.note_llm_result(FAST, ok=False)
    router.note_llm_result(FAST, ok=True)  # success clears the count
    router.note_llm_result(FAST, ok=False)
    assert router.candidates() == [FAST, BACKUP]
    router.note_llm_result(FAST, ok=False)
    assert router.candidates() == [BACKUP]


def test_candidates_when_every_circuit_is_open() -> None:
    breaker = CircuitBreaker(threshold=1, clock=Clock())
    breaker.failure("ollama")
    router = ModelRouter(FAST, STRONG, breaker=breaker)
    assert router.candidates() == [FAST]


def test_feature_matches_page_by_title_name_and_key() -> None:
    assert feature_matches_page(MAP, "Can you show me the sales numbers?")
    assert feature_matches_page(MAP, "How does invoicing work")
    assert feature_matches_page(MAP, "open the reports")  # page key part


def test_feature_matches_page_by_purpose_or_description_needs_two_words() -> None:
    assert feature_matches_page(MAP, "how do I invite colleagues")
    assert feature_matches_page(MAP, "can it send reminders to overdue customers")
    assert not feature_matches_page(MAP, "what about customers in payroll")


def test_feature_matches_page_without_match() -> None:
    assert not feature_matches_page(MAP, "Show me the inventory forecasting module")


def test_small_talk_counts_as_matched() -> None:
    assert feature_matches_page(MAP, "yes please, thank you")
    assert feature_matches_page(MAP, "")
