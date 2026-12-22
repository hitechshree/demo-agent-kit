"""Localised meeting commands (04-worker.md section 12.3, "localised lists per language"; ADR 0039).

Same rules as the English matcher in `meeting/commands.py`: the command must come right after the agent's
name, and leave/resume phrases must also end the utterance (polite `command_fillers` around them are allowed).
English is delegated to `meeting.commands.match_command` unchanged.

Tokens keep combining marks (Indic vowel signs, viramas, Arabic harakat): `\\w` alone would split "रुको"
into pieces. Text is NFC-normalised and lower-cased, like the lines files.
"""

from __future__ import annotations

import unicodedata
from collections.abc import Sequence

from demo_agent.contracts.models import MeetingCommandKind
from demo_agent.i18n.languages import DEFAULT_LANGUAGE, get
from demo_agent.i18n.lines import Lines, load_lines
from demo_agent.meeting import lines as meeting_lines
from demo_agent.meeting.commands import match_command
from demo_agent.meeting.text import matches_name

# Checked in this order: "stop recording" before "pause" (a pause word may be part of it); must-end flags as
# in meeting/commands.py.
ORDER: tuple[tuple[MeetingCommandKind, bool], ...] = (
    (MeetingCommandKind.stop_recording, False),
    (MeetingCommandKind.pause, False),
    (MeetingCommandKind.leave, True),
    (MeetingCommandKind.resume, True),
)
_WORD_CATEGORIES = ("L", "M", "N")


def script_tokens(text: str) -> list[str]:
    """Lower-cased words of any script; letters, marks, digits and apostrophes stay together."""
    words: list[str] = []
    current: list[str] = []
    for ch in unicodedata.normalize("NFC", text).lower():
        if ch == "'" or unicodedata.category(ch)[0] in _WORD_CATEGORIES or ch in "‌‍":
            current.append(ch)
        elif current:
            words.append("".join(current))
            current = []
    if current:
        words.append("".join(current))
    return [w.strip("'‌‍") for w in words if w.strip("'‌‍")]


def _forms(name: str, aliases: Sequence[str]) -> tuple[str, ...]:
    return tuple(dict.fromkeys(t for n in (name, *aliases) for t in script_tokens(n)))


def _strip(words: list[str], fillers: frozenset[str], *, lead: bool) -> list[str]:
    while words and (words[0] if lead else words[-1]) in fillers:
        words = words[1:] if lead else words[:-1]
    return words


def _match_lines(after: list[str], lines: Lines) -> MeetingCommandKind | None:
    fillers = frozenset(w for f in lines.command_fillers for w in script_tokens(f))
    after = _strip(after, fillers, lead=True)
    for kind, must_end in ORDER:
        for phrase in lines.commands.phrases(kind.value):
            target = script_tokens(phrase)
            if not target or after[: len(target)] != target:
                continue
            if not must_end or not _strip(after[len(target) :], fillers, lead=False):
                return kind
    return None


def match_localized_command(
    text: str, name: str, languages: Sequence[str], aliases: Sequence[str] = ()
) -> MeetingCommandKind | None:
    """A command in English or in any of the session's languages (persona languages), else None."""
    english = match_command(text, name, aliases, languages=[meeting_lines.load(DEFAULT_LANGUAGE)])
    if english is not None:
        return english
    words = script_tokens(text)
    forms = _forms(name, aliases)
    at = next((i for i, w in enumerate(words) if matches_name(w, forms)), -1)
    if at < 0:
        return None
    after = words[at + 1 :]
    codes = dict.fromkeys(lang.code for lang in map(get, languages) if lang is not None)
    for code in codes:
        if code == DEFAULT_LANGUAGE:
            continue
        kind = _match_lines(after, load_lines(code))
        if kind is not None:
            return kind
    return None
