"""Localised meeting lines (`meeting/lines/<lang>.yaml`): command phrases, fixed replies and the disclosure.

Command phrases of every loaded language are matched on every utterance (people switch language mid-call);
replies use the meeting's language, falling back to English.

A supported language without its own meeting file (ADR 0039: 24 of the 26) gets its command phrases and
fillers from `i18n/lines/<lang>.yaml`; its replies stay English until translated, and `meeting/disclosure.py`
takes its disclosure from the same i18n file.
"""

from __future__ import annotations

from functools import lru_cache
from pathlib import Path

import yaml
from pydantic import BaseModel, ConfigDict, Field

from demo_agent.contracts.models import MeetingCommandKind
from demo_agent.i18n import languages as catalog
from demo_agent.i18n import lines as i18n_lines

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


# Checked top to bottom ("stop recording" before "stop"); leave and resume must end the utterance.
_COMMAND_ORDER = (
    (MeetingCommandKind.stop_recording, False),
    (MeetingCommandKind.pause, False),
    (MeetingCommandKind.leave, True),
    (MeetingCommandKind.resume, True),
)


def available_languages() -> tuple[str, ...]:
    """Languages with their own meeting file."""
    return tuple(sorted(p.stem for p in LINES_DIR.glob("*.yaml")))


def has_own_lines(language: str) -> bool:
    return _code(language) in available_languages()


def _code(language: str) -> str:
    return language.split("-")[0].lower()


@lru_cache(maxsize=64)
def load(language: str) -> MeetingLines:
    """Lines for a language code ("hi", "hi-IN"); English when the language is not supported."""
    code = _code(language)
    if code not in available_languages():
        if catalog.is_supported(code):
            return _from_i18n(code)
        code = DEFAULT_LANGUAGE
    raw = yaml.safe_load((LINES_DIR / f"{code}.yaml").read_text(encoding="utf-8"))
    return MeetingLines.model_validate(raw)


def _from_i18n(code: str) -> MeetingLines:
    """Meeting lines from `i18n/lines/<code>.yaml`: commands and fillers localised, the rest English."""
    source = i18n_lines.load_lines(code)
    english = load(DEFAULT_LANGUAGE)
    fillers = frozenset(source.command_fillers)
    commands = tuple(
        CommandPhrases(kind=kind, must_end=must_end, phrases=source.commands.phrases(kind.value))
        for kind, must_end in _COMMAND_ORDER
    )
    return MeetingLines(
        language=code,
        lead_fillers=fillers,
        tail_fillers=fillers,
        commands=commands,
        replies=english.replies,
        disclosure=english.disclosure,  # unused: disclosure.py reads i18n lines for these languages
    )


def all_lines() -> tuple[MeetingLines, ...]:
    """Own files first (English first), then the other supported languages in catalog order."""
    own = available_languages()
    ordered = sorted(own, key=lambda code: code != DEFAULT_LANGUAGE)
    others = [code for code in catalog.SUPPORTED_CODES if code not in own]
    return tuple(load(code) for code in (*ordered, *others))
