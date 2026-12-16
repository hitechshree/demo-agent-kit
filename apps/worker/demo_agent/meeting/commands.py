"""Meeting voice and chat commands (04-worker.md section 12.3), phrase lists in `meeting/lines/<lang>.yaml`.

A command must come right after the agent's name ("Eva, pause"; "thank you Eva, you can go"). Leave and
resume phrases must also end the utterance, so requests such as "Eva, you can go to the reports page" or
"Eva, go ahead and show invoices" are questions for the agent, not commands. The phrases of every language
file are tried, in file order (English first), and within a file in the order listed.
"""

from __future__ import annotations

from collections.abc import Sequence

from demo_agent.contracts.models import MeetingCommandKind
from demo_agent.meeting import lines as lines_mod
from demo_agent.meeting.text import find_name, name_forms, tokens


def _strip_lead(words: list[str], fillers: frozenset[str]) -> list[str]:
    while words and words[0] in fillers:
        words = words[1:]
    return words


def _strip_tail(words: list[str], fillers: frozenset[str]) -> list[str]:
    while words and words[-1] in fillers:
        words = words[:-1]
    return words


def _match_in(after_name: list[str], lines: lines_mod.MeetingLines) -> MeetingCommandKind | None:
    lead = frozenset(tokens(" ".join(lines.lead_fillers)))
    tail = frozenset(tokens(" ".join(lines.tail_fillers)))
    after = _strip_lead(after_name, lead)
    for command in lines.commands:
        for phrase in command.phrases:
            target = tokens(phrase)
            if after[: len(target)] != target:
                continue
            if not command.must_end or not _strip_tail(after[len(target) :], tail):
                return command.kind
    return None


def match_command(
    text: str,
    name: str,
    aliases: Sequence[str] = (),
    languages: Sequence[lines_mod.MeetingLines] | None = None,
) -> MeetingCommandKind | None:
    words = tokens(text)
    at = find_name(words, name_forms(name, aliases))
    if at < 0:
        return None
    for lines in languages if languages is not None else lines_mod.all_lines():
        kind = _match_in(words[at + 1 :], lines)
        if kind is not None:
            return kind
    return None
