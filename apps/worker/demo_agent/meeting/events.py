"""What a meeting transport delivers to the worker (04-worker.md section 12.1). Provider-neutral."""

from __future__ import annotations

import dataclasses
import time
from dataclasses import dataclass, field

from demo_agent.contracts.models import MeetingBotState


@dataclass(frozen=True)
class Participant:
    """A person in the meeting as the provider reports them. `email` is personal data: never logged."""

    participant_id: str
    name: str
    is_host: bool = False
    email: str | None = None


@dataclass(frozen=True)
class Utterance:
    """One final transcript segment from one participant (speaker-attributed by the provider)."""

    speaker_id: str
    speaker_name: str
    text: str
    at: float = field(default_factory=time.monotonic)
    is_rep: bool = False  # host or a tenant user (handover rule 3)
    duration_ms: int | None = None  # first to last word, when the provider sends word timings
    language: str | None = None


@dataclass(frozen=True)
class ChatPost:
    sender_id: str
    sender_name: str
    text: str
    at: float = field(default_factory=time.monotonic)


@dataclass(frozen=True)
class BotStateChange:
    state: MeetingBotState
    at: float = field(default_factory=time.monotonic)


@dataclass(frozen=True)
class ParticipantJoined:
    participant: Participant
    at: float = field(default_factory=time.monotonic)


@dataclass(frozen=True)
class ParticipantLeft:
    participant_id: str
    at: float = field(default_factory=time.monotonic)


@dataclass(frozen=True)
class ScreenshareChanged:
    """A participant started (`on`) or stopped sharing their screen."""

    participant_id: str
    on: bool
    at: float = field(default_factory=time.monotonic)


@dataclass(frozen=True)
class AudioFrame:
    """16 kHz mono PCM s16le. `participant_id` None = mixed audio of the whole call."""

    participant_id: str | None
    pcm: bytes
    sample_rate: int = 16_000
    at: float = field(default_factory=time.monotonic)


TransportEvent = (
    Utterance
    | ChatPost
    | BotStateChange
    | ParticipantJoined
    | ParticipantLeft
    | ScreenshareChanged
    | AudioFrame
)


def is_own(event: TransportEvent, bot_participant_id: str) -> bool:
    """The bot hears itself in the meeting; its own audio, speech, chat and presence are dropped (12.1)."""
    if isinstance(event, Utterance):
        return event.speaker_id == bot_participant_id
    if isinstance(event, ChatPost):
        return event.sender_id == bot_participant_id
    if isinstance(event, AudioFrame | ParticipantLeft | ScreenshareChanged):
        return event.participant_id == bot_participant_id
    if isinstance(event, ParticipantJoined):
        return event.participant.participant_id == bot_participant_id
    return False


def stamped(event: TransportEvent, now: float) -> TransportEvent:
    return dataclasses.replace(event, at=now)
