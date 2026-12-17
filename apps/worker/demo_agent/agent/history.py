"""Conversation history (04-worker.md section 9; prompt 05-prompts.md section 2).

The last `verbatim_turns` turns are sent verbatim (buyer text, agent text, each tool call + result compacted
to one line). Older turns are folded into a running summary by the fast model every `summarise_every` turns.
Turns that left the verbatim window but are not folded yet stay visible (so nothing disappears between two
summaries); `messages()` trims oldest-first to `budget_chars` (6k tokens ~ 24k chars).
Untrusted text (screen/doc tags, a fake `</conversation>`) is neutralised before it reaches a prompt.
"""

from __future__ import annotations

import asyncio
import re
from collections.abc import Sequence
from dataclasses import dataclass
from pathlib import Path

import structlog
from jinja2 import Environment, FileSystemLoader, StrictUndefined

from demo_agent.agent.prompts import neutralize_untrusted
from demo_agent.providers.llm import ChatMessage, LlmProvider

log = structlog.get_logger(__name__)

SUMMARY_TEMPLATE = "history_summary/v1.md"
SUMMARY_MAX_WORDS = 120
SUMMARY_PREFIX = "Conversation so far (summary): "
MAX_ACTION_CHARS = 200
DEFAULT_SUMMARY_TIMEOUT_S = 30.0
# Unfolded turns kept when summaries keep failing; older ones are dropped.
MAX_UNFOLDED_FACTOR = 3
_CONVERSATION_TAG = re.compile(r"<(?=\s*/?\s*conversation\b)", re.IGNORECASE)
_ENV = Environment(
    loader=FileSystemLoader(Path(__file__).parent / "prompt_templates"),
    undefined=StrictUndefined,
    autoescape=False,  # noqa: S701 - plain-text LLM prompt, not HTML
)


@dataclass(frozen=True)
class HistoryTurn:
    user_text: str
    assistant_text: str
    actions: tuple[str, ...] = ()

    def assistant_content(self) -> str:
        lines = [self.assistant_text, *(f"[action] {a}" for a in self.actions)]
        # Some providers reject an empty assistant message (e.g. every sentence was filtered).
        return "\n".join(line for line in lines if line) or "(no reply)"

    def as_text(self) -> str:
        parts = [f"Buyer: {self.user_text}", f"Agent: {self.assistant_text}"]
        parts += [f"Action: {a}" for a in self.actions]
        return "\n".join(parts)

    def size(self) -> int:
        return len(self.user_text) + len(self.assistant_content())


def _safe(text: str) -> str:
    return _CONVERSATION_TAG.sub("&lt;", neutralize_untrusted(text))


def compact_action(action: str) -> str:
    line = " ".join(action.split())
    return line if len(line) <= MAX_ACTION_CHARS else line[: MAX_ACTION_CHARS - 3] + "..."


def cap_words(text: str, max_words: int = SUMMARY_MAX_WORDS) -> str:
    words = text.split()
    return " ".join(words[:max_words])


class History:
    def __init__(
        self,
        llm: LlmProvider,
        fast_model: str,
        *,
        verbatim_turns: int = 20,
        summarise_every: int = 10,
        budget_chars: int = 24000,
        summary_timeout_s: float = DEFAULT_SUMMARY_TIMEOUT_S,
    ) -> None:
        self._llm = llm
        self._model = fast_model
        self._verbatim = verbatim_turns
        self._every = summarise_every
        self._budget = budget_chars
        self._timeout_s = summary_timeout_s
        self._turns: list[HistoryTurn] = []  # not yet folded into the summary
        self._summary = ""
        self._total = 0

    @property
    def summary(self) -> str:
        return self._summary

    @property
    def turn_count(self) -> int:
        return self._total

    def add_turn(self, user_text: str, assistant_text: str, actions: Sequence[str] = ()) -> None:
        turn = HistoryTurn(
            user_text=_safe(user_text.strip()),
            assistant_text=_safe(assistant_text.strip()),
            actions=tuple(_safe(compact_action(a)) for a in actions if a.strip()),
        )
        limit = self._verbatim + MAX_UNFOLDED_FACTOR * self._every
        self._turns = [*self._turns, turn][-limit:]
        self._total += 1

    def amend_last_reply(self, assistant_text: str) -> None:
        """Replace the latest turn's reply (the buyer cut it off after the loop had finished)."""
        if self._turns:
            last = self._turns[-1]
            fixed = HistoryTurn(last.user_text, _safe(assistant_text.strip()), last.actions)
            self._turns = [*self._turns[:-1], fixed]

    def messages(self) -> list[ChatMessage]:
        summary = [ChatMessage(role="user", content=SUMMARY_PREFIX + self._summary)] if self._summary else []
        budget = self._budget - sum(len(m.content) for m in summary)
        kept: list[HistoryTurn] = []
        for turn in reversed(self._turns):
            if turn.size() > budget:
                if not kept:  # always keep the latest turn, cut to fit
                    kept.append(self._truncate(turn, max(budget, 0)))
                break
            kept.append(turn)
            budget -= turn.size()
        out = list(summary)
        for turn in reversed(kept):
            out.append(ChatMessage(role="user", content=turn.user_text))
            out.append(ChatMessage(role="assistant", content=turn.assistant_content()))
        return out

    @staticmethod
    def _truncate(turn: HistoryTurn, budget: int) -> HistoryTurn:
        user = turn.user_text[: budget // 2]
        assistant = turn.assistant_text[: max(budget - len(user), 0)]
        return HistoryTurn(user_text=user, assistant_text=assistant)

    def due(self) -> bool:
        return len(self._turns) - self._verbatim >= self._every

    async def maybe_summarise(self) -> bool:
        """Fold the turns older than the verbatim window into the summary. Never raises."""
        if not self.due():
            return False
        folding = self._turns[: len(self._turns) - self._verbatim]
        try:
            prompt = _ENV.get_template(SUMMARY_TEMPLATE).render(turns_text=self._turns_text(folding))
            response = await asyncio.wait_for(
                self._llm.complete(self._model, [ChatMessage(role="user", content=prompt)]), self._timeout_s
            )
            summary = cap_words(_safe(response.text.strip()))
        except Exception as exc:  # the demo must go on: keep the previous summary
            log.warning("history.summary_failed", reason=type(exc).__name__, turns=len(folding))
            return False
        if not summary:
            log.warning("history.summary_empty", turns=len(folding))
            return False
        self._summary = summary
        self._turns = self._turns[len(folding) :]
        log.info("history.summarised", folded=len(folding), words=len(summary.split()))
        return True

    def _turns_text(self, turns: Sequence[HistoryTurn]) -> str:
        parts = [f"Earlier summary: {self._summary}"] if self._summary else []
        parts += [t.as_text() for t in turns]
        return "\n\n".join(parts)
