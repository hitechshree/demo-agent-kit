"""Turn-taking settings per channel (docs/build/04-worker.md section 10)."""

from __future__ import annotations

from dataclasses import dataclass
from typing import Literal

Channel = Literal["widget", "link", "meeting"]


@dataclass(frozen=True)
class TurnTaking:
    min_speech_duration_s: float = 0.08
    min_silence_duration_s: float = 0.45
    min_endpointing_delay_s: float = 0.4
    max_endpointing_delay_s: float = 2.0
    allow_interruptions: bool = True
    min_interruption_duration_s: float = 0.5
    min_interruption_words: int = 1
    filler_after_s: float = 0.9


def turn_taking_for(channel: Channel) -> TurnTaking:
    """Meetings wait longer before ending a turn and need two words to interrupt (crosstalk is common)."""
    if channel == "meeting":
        return TurnTaking(min_silence_duration_s=0.6, min_interruption_words=2)
    return TurnTaking()
