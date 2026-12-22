"""Text the agent posts in the meeting chat (`send_meeting_chat`: max 500 chars, no markdown).

Chat is agent output like speech, so hard rules 8 and 9 apply: each sentence is checked with the turn's
`SpeechFilter` (same retrieved chunks); a sentence with an unsupported claim or a never-say phrase becomes the
"will confirm" line (once) and is reported as an open question. Links stay: the chat is where they belong.
"""

from __future__ import annotations

import re
from collections.abc import Callable
from dataclasses import dataclass

from demo_agent.agent.speech_filter import BULLET, EMOJI, MD_EMPHASIS, MD_HEADING, SpeechFilter

MAX_CHAT_CHARS = 500
_MD_LINK = re.compile(r"\[([^\]]+)\]\(([^)\s]+)\)")
_SENTENCE = re.compile(r"(?<=[.!?।])\s+")
_SPACES = re.compile(r"[ \t]+")


@dataclass(frozen=True)
class VettedChat:
    text: str
    open_questions: tuple[str, ...] = ()


def strip_markdown(text: str) -> str:
    out = _MD_LINK.sub(r"\1 (\2)", text)
    out = MD_HEADING.sub("", out)
    out = MD_EMPHASIS.sub("", out)
    out = BULLET.sub(" ", out)
    out = EMOJI.sub("", out)
    lines = [_SPACES.sub(" ", line).strip() for line in out.splitlines()]
    return "\n".join(line for line in lines if line)[:MAX_CHAT_CHARS]


def vet_chat(text: str, speech_filter: SpeechFilter | None, will_confirm_line: str) -> VettedChat:
    clean = strip_markdown(text)
    if speech_filter is None:
        return VettedChat(clean)
    kept: list[str] = []
    questions: list[str] = []
    for sentence in _SENTENCE.split(clean):
        if not sentence.strip():
            continue
        if speech_filter.claim_violation(sentence) is None:
            kept.append(sentence)
            continue
        questions.append(sentence[:300])
        if will_confirm_line not in kept:
            kept.append(will_confirm_line)
    return VettedChat(" ".join(kept)[:MAX_CHAT_CHARS], tuple(questions))


ChatGuard = Callable[[str], VettedChat]


def chat_guard(get_filter: Callable[[], SpeechFilter | None], will_confirm_line: str) -> ChatGuard:
    """A guard that uses whichever filter holds the current turn's chunks."""

    def guard(text: str) -> VettedChat:
        return vet_chat(text, get_filter(), will_confirm_line)

    return guard
