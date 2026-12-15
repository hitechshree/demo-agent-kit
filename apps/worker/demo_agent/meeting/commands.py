"""Meeting voice commands (04-worker.md section 12.3).

A command must come right after the agent's name ("Eva, pause"; "thank you Eva, you can go"). Leave and
resume phrases must also end the utterance, so requests such as "Eva, you can go to the reports page" or
"Eva, go ahead and show invoices" are questions for the agent, not commands.
"""

from __future__ import annotations

from collections.abc import Sequence

from demo_agent.contracts.models import MeetingCommandKind
from demo_agent.meeting.text import find_name, name_forms, tokens

LEAD_FILLERS = frozenset({"please", "now", "ok", "okay", "so", "um", "uh", "and", "just"})
TAIL_FILLERS = frozenset(
    {"please", "now", "then", "thanks", "thank", "you", "everyone", "all", "for", "today"}
)

# (command, phrases, must end the utterance), checked in order: "stop recording" before "stop talking".
PHRASES: tuple[tuple[MeetingCommandKind, tuple[str, ...], bool], ...] = (
    (MeetingCommandKind.stop_recording, ("stop recording", "don't record", "do not record"), False),
    (MeetingCommandKind.pause, ("pause", "hold on", "stop talking", "be quiet"), False),
    (
        MeetingCommandKind.leave,
        ("you can leave", "leave", "you can drop off", "drop off", "that's all", "you can go"),
        True,
    ),
    (MeetingCommandKind.resume, ("you can continue", "resume", "continue", "go ahead"), True),
)


def _strip_lead(words: list[str]) -> list[str]:
    while words and words[0] in LEAD_FILLERS:
        words = words[1:]
    return words


def _strip_tail(words: list[str]) -> list[str]:
    while words and words[-1] in TAIL_FILLERS:
        words = words[:-1]
    return words


def match_command(text: str, name: str, aliases: Sequence[str] = ()) -> MeetingCommandKind | None:
    words = tokens(text)
    at = find_name(words, name_forms(name, aliases))
    if at < 0:
        return None
    after = _strip_lead(words[at + 1 :])
    for kind, phrases, must_end in PHRASES:
        for phrase in phrases:
            target = tokens(phrase)
            if after[: len(target)] != target:
                continue
            rest = after[len(target) :]
            if not must_end or not _strip_tail(rest):
                return kind
    return None
