"""Meeting voice commands (04-worker.md section 12.3), matched on the words after the agent's name."""

from __future__ import annotations

from collections.abc import Sequence

from demo_agent.contracts.models import MeetingCommandKind
from demo_agent.meeting.text import find_name, name_forms, tokens

# Phrase lists (English). Checked in this order: "stop recording" before the "stop talking" pause phrase.
PHRASES: tuple[tuple[MeetingCommandKind, tuple[str, ...]], ...] = (
    (MeetingCommandKind.stop_recording, ("stop recording", "don't record", "do not record")),
    (MeetingCommandKind.leave, ("leave", "you can drop off", "that's all", "you can go", "drop off")),
    (MeetingCommandKind.pause, ("pause", "hold on", "stop talking", "be quiet")),
    (MeetingCommandKind.resume, ("resume", "continue", "go ahead", "you can continue")),
)


def _contains(words: Sequence[str], phrase: str) -> bool:
    target = tokens(phrase)
    n = len(target)
    return any(list(words[i : i + n]) == target for i in range(len(words) - n + 1))


def match_command(text: str, name: str, aliases: Sequence[str] = ()) -> MeetingCommandKind | None:
    """The command in `text`, if it follows the agent's name ("Eva, pause"; "thank you Eva, you can go")."""
    words = tokens(text)
    at = find_name(words, name_forms(name, aliases))
    if at < 0:
        return None
    after = words[at + 1 :]
    for kind, phrases in PHRASES:
        if any(_contains(after, p) for p in phrases):
            return kind
    return None
