"""Localised meeting lines (`meeting/lines/<lang>.yaml`): command phrases, fixed replies and the disclosure.

Command phrases of every loaded language are matched on every utterance (people switch language mid-call);
replies use the meeting's language, falling back to English.
"""

from __future__ import annotations

from functools import lru_cache
from pathlib import Path

import yaml
from pydantic import BaseModel, ConfigDict, Field

from demo_agent.contracts.models import MeetingCommandKind

LINES_DIR = Path(__file__).with_name("lines")
DEFAULT_LANGUAGE = "en"


class _Frozen(BaseModel):
    model_config = ConfigDict(frozen=True, extra="forbid")


class CommandPhrases(_Frozen):
    kind: MeetingCommandKind
    must_end: bool
    phrases: tuple[str, ...] = Field(min_length=1)


class Replies(_Frozen):
    paused: str
    recording_stopped: str
    not_recording: str
    closing: str
    screenshare_wait: str
    time_limit: str
    queued: str
    next_question: str


class DisclosureLines(_Frozen):
    chat: str
    chat_recording: str
    spoken: str
    spoken_transcribed: str
    spoken_recorded: str


class MeetingLines(_Frozen):
    language: str
    lead_fillers: frozenset[str]
    tail_fillers: frozenset[str]
    commands: tuple[CommandPhrases, ...]
    replies: Replies
    disclosure: DisclosureLines


def available_languages() -> tuple[str, ...]:
    return tuple(sorted(p.stem for p in LINES_DIR.glob("*.yaml")))


@lru_cache(maxsize=16)
def load(language: str) -> MeetingLines:
    """Lines for a language code ("hi", "hi-IN"); English when the language has no file."""
    code = language.split("-")[0].lower()
    if code not in available_languages():
        code = DEFAULT_LANGUAGE
    raw = yaml.safe_load((LINES_DIR / f"{code}.yaml").read_text(encoding="utf-8"))
    return MeetingLines.model_validate(raw)


def all_lines() -> tuple[MeetingLines, ...]:
    return tuple(load(code) for code in available_languages())
