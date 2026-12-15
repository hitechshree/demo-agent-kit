"""Model routing (04-worker.md section 9): fast by default, strong when the turn looks hard.

Escalate to the strong model after 2 consecutive tool failures (a refusal such as FORBIDDEN resets the streak,
as in loop.py: the guardrail worked, the model did not fail), when a playbook failed, or when the request
probably needs more than 3 navigation steps (estimate: no page or feature in the map matches it).
De-escalate after a successful turn. `candidates` lists the chosen model and then the fallbacks whose provider
circuit is closed (`session.recovery.CircuitBreaker`), for `LlmGuard`-style retries.
"""

from __future__ import annotations

import re
from collections.abc import Sequence

import structlog

from demo_agent.knowledge.map_client import ProductMap
from demo_agent.providers.llm import split_model_id
from demo_agent.session.recovery import CircuitBreaker

log = structlog.get_logger(__name__)

ESCALATE_AFTER_FAILURES = 2
_WORD = re.compile(r"[a-z0-9]+")
_STOPWORDS_TEXT = (
    "the and for you your can how what show see let lets please want would like could does this "
    "that with from into about there here have has our are was were will just some any all its "
    "use using work works page screen app tell more also then them they able way where which when "
    "who why get give need look much many yes okay sure thanks thank hello next now one out over "
    "not but"
)
_STOPWORDS = frozenset(_STOPWORDS_TEXT.split())


def _tokens(text: str) -> set[str]:
    words = (w.removesuffix("s") if len(w) > 4 else w for w in _WORD.findall(text.lower()))
    return {w for w in words if len(w) >= 3 and w not in _STOPWORDS}


def feature_matches_page(product_map: ProductMap, utterance: str) -> bool:
    """True when some page or feature of the map plausibly matches what the buyer asked for.

    One shared meaningful word with a feature name, page title or page key is a match; two shared words with
    a feature description or page purpose are a match. An utterance without meaningful words (small talk)
    counts as matched, so it never escalates.
    """
    asked = _tokens(utterance)
    if not asked:
        return True
    for page in product_map.pages:
        if asked & _tokens(f"{page.title} {page.key.replace('.', ' ')}"):
            return True
        if len(asked & _tokens(page.purpose)) >= 2:
            return True
    for feature in product_map.features:
        if asked & _tokens(feature.name):
            return True
        if len(asked & _tokens(f"{feature.description} {' '.join(feature.talking_points)}")) >= 2:
            return True
    return False


class ModelRouter:
    def __init__(
        self,
        fast: str,
        strong: str,
        fallbacks: Sequence[str] = (),
        breaker: CircuitBreaker | None = None,
    ) -> None:
        self._fast = fast
        self._strong = strong
        self._fallbacks = tuple(fallbacks)
        self._breaker = breaker or CircuitBreaker()
        self._failures = 0
        self._escalated = False

    @property
    def escalated(self) -> bool:
        return self._escalated

    def choose(self) -> str:
        return self._strong if self._escalated else self._fast

    def candidates(self) -> list[str]:
        ordered: list[str] = []
        for model in (self.choose(), *self._fallbacks):
            if model not in ordered:
                ordered.append(model)
        usable = [m for m in ordered if not self._breaker.is_open(split_model_id(m)[0])]
        return usable or ordered[:1]  # every circuit open: still try the chosen model

    def note_llm_result(self, model: str, ok: bool) -> None:
        """Feeds the provider circuit breaker (5xx/429/timeouts), so `candidates` skips a failing provider."""
        provider = split_model_id(model)[0]
        if ok:
            self._breaker.success(provider)
        else:
            self._breaker.failure(provider)

    def note_tool_result(self, ok: bool, refusal: bool) -> None:
        if ok or refusal:
            self._failures = 0
            return
        self._failures += 1
        if self._failures >= ESCALATE_AFTER_FAILURES:
            self._escalate("tool_failures")

    def note_playbook_failed(self) -> None:
        self._escalate("playbook_failed")

    def note_needs_navigation(self, page_matched: bool) -> None:
        if not page_matched:
            self._escalate("no_matching_page")

    def note_turn_succeeded(self) -> None:
        self._failures = 0
        if self._escalated:
            log.info("llm.deescalated", model=self._fast)
        self._escalated = False

    def _escalate(self, reason: str) -> None:
        if not self._escalated:
            log.info("llm.escalated", reason=reason, model=self._strong)
        self._escalated = True
