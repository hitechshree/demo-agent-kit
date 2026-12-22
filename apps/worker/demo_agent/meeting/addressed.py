"""Addressed-to-agent decision for meeting mode (04-worker.md section 12.2).

Speak when the agent is woken by name (rule 1), when a rep hands over with the name and an imperative
(rule 3), when someone mentions the agent in chat (rule 4), or for a follow-up question within 20 s of the
agent speaking that the classifier accepts with confidence >= 0.7 (rule 2). Never when two humans are
mid-exchange, unless rule 1 or 3.
"""

from __future__ import annotations

import asyncio
import itertools
import json
import time
from collections import deque
from collections.abc import Callable, Sequence
from dataclasses import dataclass
from typing import Any, Literal, Protocol

import structlog

from demo_agent.agent import prompts
from demo_agent.meeting.text import find_name, matches_name, name_forms, tokens
from demo_agent.meeting.transport_ws import ChatPost, Utterance
from demo_agent.providers.llm import ChatMessage, LlmError, LlmProvider

log = structlog.get_logger(__name__)

WAKE_WINDOW_WORDS = 5
HANDOVER_WINDOW_WORDS = 3
FOLLOW_UP_WINDOW_S = 20.0
MID_EXCHANGE_S = 4.0
CLASSIFIER_TIMEOUT_S = 0.3
MIN_CONFIDENCE = 0.7
HISTORY = 6
INTERROGATIVES = frozenset(
    [
        "what",
        "how",
        "why",
        "when",
        "where",
        "which",
        "who",
        "whose",
        "can",
        "could",
        "would",
        "will",
        "is",
        "are",
        "do",
        "does",
        "did",
        "should",
        "may",
        "shall",
        "show",
        "tell",
        "explain",
    ]
)
IMPERATIVES = frozenset(
    ["show", "open", "go", "take", "walk", "demo", "explain", "pull", "bring", "click", "navigate"]
)

Rule = Literal["wake", "follow_up", "handover", "chat", "none"]


@dataclass(frozen=True)
class Decision:
    addressed: bool
    rule: Rule
    confidence: float
    speaker: str
    question: str = ""


@dataclass(frozen=True)
class ClassifierResult:
    addressed: bool
    confidence: float
    question: str = ""


class AddressedClassifier(Protocol):
    async def classify(
        self, recent: tuple[tuple[str, str], ...], seconds_since_agent: int, agent_last_text: str
    ) -> ClassifierResult: ...


def is_wake(text: str, forms: Sequence[str]) -> bool:
    words = tokens(text)
    if find_name(words[:WAKE_WINDOW_WORDS], forms) >= 0:
        return True
    return any(w == "hey" and matches_name(n, forms) for w, n in itertools.pairwise(words))


def is_question(text: str) -> bool:
    words = tokens(text)
    return text.rstrip().endswith("?") or (bool(words) and words[0] in INTERROGATIVES)


def is_handover(utterance: Utterance, forms: Sequence[str]) -> bool:
    """A rep says the agent's name followed closely by an imperative ("Eva, please open reports")."""
    if not utterance.is_rep:
        return False
    words = tokens(utterance.text)
    at = find_name(words, forms)
    return at >= 0 and any(w in IMPERATIVES for w in words[at + 1 : at + 1 + HANDOVER_WINDOW_WORDS])


def chat_mentions(text: str, forms: Sequence[str]) -> bool:
    return find_name(tokens(text), forms) >= 0


class AddressedDecider:
    """Keeps the last utterances and when the agent last spoke; decides per final utterance or chat post."""

    def __init__(
        self,
        name: str,
        aliases: Sequence[str] = (),
        classifier: AddressedClassifier | None = None,
        on_event: Callable[[str, dict[str, Any]], None] | None = None,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self.name = name
        self._forms = name_forms(name, aliases)
        self._classifier = classifier
        self._on_event = on_event
        self._clock = clock
        self._recent: deque[Utterance] = deque(maxlen=HISTORY)
        self._agent_spoke_at: float | None = None
        self._agent_last_text = ""

    def agent_spoke(self, text: str) -> None:
        self._agent_spoke_at = self._clock()
        self._agent_last_text = text
        self._recent.append(Utterance("agent", self.name, text, self._agent_spoke_at))

    async def on_chat(self, post: ChatPost) -> Decision:
        hit = chat_mentions(post.text, self._forms)
        return self._emit(
            Decision(hit, "chat" if hit else "none", 1.0 if hit else 0.0, post.sender_name, post.text)
        )

    async def on_utterance(self, utterance: Utterance) -> Decision:
        mid_exchange = self._humans_mid_exchange(utterance)
        self._recent.append(utterance)
        speaker = utterance.speaker_name
        if is_wake(utterance.text, self._forms):
            return self._emit(Decision(True, "wake", 1.0, speaker, utterance.text))
        if is_handover(utterance, self._forms):
            return self._emit(Decision(True, "handover", 1.0, speaker, utterance.text))
        if mid_exchange or not self._follow_up_window() or not is_question(utterance.text):
            return self._emit(Decision(False, "none", 0.0, speaker))
        result = await self._classify()
        addressed = result.addressed and result.confidence >= MIN_CONFIDENCE
        rule: Rule = "follow_up" if addressed else "none"
        return self._emit(
            Decision(addressed, rule, result.confidence, speaker, result.question or utterance.text)
        )

    def _humans_mid_exchange(self, utterance: Utterance) -> bool:
        if not self._recent:
            return False
        last = self._recent[-1]
        return (
            last.speaker_id != "agent"
            and last.speaker_id != utterance.speaker_id
            and utterance.at - last.at <= MID_EXCHANGE_S
        )

    def _follow_up_window(self) -> bool:
        return self._agent_spoke_at is not None and self._clock() - self._agent_spoke_at <= FOLLOW_UP_WINDOW_S

    async def _classify(self) -> ClassifierResult:
        if self._classifier is None:
            return ClassifierResult(False, 0.0)
        since = int(self._clock() - (self._agent_spoke_at or self._clock()))
        recent = tuple((u.speaker_name, u.text) for u in self._recent)
        try:
            return await asyncio.wait_for(
                self._classifier.classify(recent, since, self._agent_last_text), timeout=CLASSIFIER_TIMEOUT_S
            )
        except TimeoutError:
            log.info("meeting.classifier_timeout")
        except (LlmError, ValueError, TypeError, OverflowError) as exc:
            log.warning("meeting.classifier_failed", error=type(exc).__name__)
        return ClassifierResult(False, 0.0)

    def _emit(self, decision: Decision) -> Decision:
        if self._on_event is not None:
            self._on_event(
                "meeting.addressed_check",
                {
                    "addressed": decision.addressed,
                    "confidence": decision.confidence,
                    "speaker": decision.speaker,
                    "rule": decision.rule,  # wake | handover | follow_up | chat | none (dashboard 5)
                },
            )
        return decision


class LlmAddressedClassifier:
    """The `meeting_addressed` prompt on the fast model; JSON reply."""

    def __init__(self, llm: LlmProvider, model: str, persona_name: str) -> None:
        self._llm, self._model, self._name = llm, model, persona_name

    async def classify(
        self, recent: tuple[tuple[str, str], ...], seconds_since_agent: int, agent_last_text: str
    ) -> ClassifierResult:
        prompt = prompts.render_meeting_addressed(self._name, recent, seconds_since_agent, agent_last_text)
        response = await self._llm.complete(self._model, [ChatMessage(role="user", content=prompt)])
        return parse_classifier_reply(response.text)


def parse_classifier_reply(text: str) -> ClassifierResult:
    start, end = text.find("{"), text.rfind("}")
    if start < 0 or end < start:
        raise ValueError("classifier reply has no JSON object")
    data = json.loads(text[start : end + 1])
    if not isinstance(data, dict):
        raise ValueError("classifier reply is not an object")
    raw = data.get("confidence")
    confidence = float(raw) if isinstance(raw, int | float) and not isinstance(raw, bool) else 0.0
    if confidence != confidence:  # NaN
        confidence = 0.0
    return ClassifierResult(
        addressed=data.get("addressed") is True,
        confidence=min(max(confidence, 0.0), 1.0),
        question=str(data.get("question") or "")[:500],
    )
