"""Multi-speaker tracking (task 2.3 item 7; ADR 0035, ADR 0038).

`ParticipantTracker` keeps who is in the call, who is a rep (host, or a tenant user's email), and each
participant's talk time and turns. `ParticipantSync` writes the rows to `meetings.participants` through
Core.Api (`PUT /internal/v1/worker/meeting/participants`, worker JWT; the worker has no database access): at
most every `SYNC_INTERVAL_S` while something changed, and once more when the meeting ends. Emails are sent to
Core.Api only; they are never logged or put in events (hard rule 12).
"""

from __future__ import annotations

import asyncio
import time
from collections.abc import Callable, Iterable, Sequence
from dataclasses import dataclass
from datetime import UTC, datetime
from typing import Protocol

import httpx
import structlog
from pydantic import BaseModel, ConfigDict, Field

from demo_agent.meeting.events import Participant, Utterance
from demo_agent.meeting.text import tokens

log = structlog.get_logger(__name__)

PARTICIPANTS_PATH = "/internal/v1/worker/meeting/participants"
SYNC_INTERVAL_S = 5.0
HTTP_TIMEOUT_S = 2.0
MS_PER_WORD = 400  # 150 words per minute, the same estimate PostProcessing uses (ADR 0035)
MAX_PARTICIPANTS = 200


class ParticipantRecord(BaseModel):
    """One `meetings.participants` row as the worker reports it."""

    model_config = ConfigDict(frozen=True)

    provider_participant_id: str = Field(min_length=1, max_length=200)
    display_name: str = Field(min_length=1, max_length=200)
    email: str | None = None
    is_host: bool = False
    first_seen_at: datetime
    talk_time_s: int = Field(ge=0)


class ParticipantsUpdate(BaseModel):
    model_config = ConfigDict(frozen=True)

    participants: tuple[ParticipantRecord, ...]


class ParticipantSink(Protocol):
    async def upsert(self, update: ParticipantsUpdate) -> None: ...


@dataclass
class _Row:
    participant: Participant
    first_seen_at: datetime
    present: bool = True
    talk_ms: int = 0
    turns: int = 0


class ParticipantTracker:
    def __init__(
        self,
        bot_participant_id: str,
        rep_emails: Iterable[str] = (),
        now_utc: Callable[[], datetime] = lambda: datetime.now(UTC),
    ) -> None:
        self._bot = bot_participant_id
        self._reps = frozenset(e.strip().lower() for e in rep_emails if e.strip())
        self._now = now_utc
        self._rows: dict[str, _Row] = {}
        self.dirty = False

    def joined(self, participant: Participant) -> None:
        if participant.participant_id == self._bot:
            return
        row = self._rows.get(participant.participant_id)
        if row is None:
            if len(self._rows) >= MAX_PARTICIPANTS:
                return
            self._rows[participant.participant_id] = _Row(participant, self._now())
        else:
            row.participant = participant
            row.present = True
        self.dirty = True

    def left(self, participant_id: str) -> None:
        row = self._rows.get(participant_id)
        if row is not None and row.present:
            row.present = False
            self.dirty = True

    def spoke(self, utterance: Utterance) -> None:
        if utterance.speaker_id == self._bot:
            return
        if utterance.speaker_id not in self._rows:  # transcript before (or without) a join event
            self.joined(Participant(utterance.speaker_id, utterance.speaker_name, is_host=utterance.is_rep))
        row = self._rows.get(utterance.speaker_id)
        if row is None:
            return
        row.present = True
        row.turns += 1
        row.talk_ms += (
            utterance.duration_ms
            if utterance.duration_ms is not None
            else len(tokens(utterance.text)) * MS_PER_WORD
        )
        self.dirty = True

    def is_rep(self, participant_id: str) -> bool:
        row = self._rows.get(participant_id)
        if row is None:
            return False
        email = (row.participant.email or "").lower()
        return row.participant.is_host or (bool(email) and email in self._reps)

    @property
    def humans_present(self) -> int:
        return sum(1 for r in self._rows.values() if r.present)

    @property
    def seen_anyone(self) -> bool:
        return bool(self._rows)

    def talk_time_s(self, participant_id: str) -> int:
        row = self._rows.get(participant_id)
        return 0 if row is None else round(row.talk_ms / 1000)

    def turns(self, participant_id: str) -> int:
        row = self._rows.get(participant_id)
        return 0 if row is None else row.turns

    def snapshot(self) -> ParticipantsUpdate:
        self.dirty = False
        return ParticipantsUpdate(
            participants=tuple(
                ParticipantRecord(
                    provider_participant_id=pid[:200],
                    display_name=r.participant.name[:200],
                    email=r.participant.email,
                    is_host=r.participant.is_host,
                    first_seen_at=r.first_seen_at,
                    talk_time_s=round(r.talk_ms / 1000),
                )
                for pid, r in self._rows.items()
            )
        )


class ParticipantSync:
    """Debounced writes of the tracker to a sink; failures are logged and retried on the next change."""

    def __init__(
        self,
        tracker: ParticipantTracker,
        sink: ParticipantSink,
        interval_s: float = SYNC_INTERVAL_S,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._tracker = tracker
        self._sink = sink
        self._interval = interval_s
        self._clock = clock
        self._last: float | None = None
        self._task: asyncio.Task[None] | None = None

    def maybe_sync(self) -> None:
        if not self._tracker.dirty or (self._task is not None and not self._task.done()):
            return
        if self._last is not None and self._clock() - self._last < self._interval:
            return
        self._last = self._clock()
        self._task = asyncio.ensure_future(self._write(self._tracker.snapshot()))

    async def flush(self) -> None:
        if self._task is not None:
            await asyncio.gather(self._task, return_exceptions=True)
        if self._tracker.dirty:
            await self._write(self._tracker.snapshot())

    async def _write(self, update: ParticipantsUpdate) -> None:
        try:
            await self._sink.upsert(update)
        except Exception as exc:  # a failed write never affects the meeting; the next change retries
            self._tracker.dirty = True
            log.warning("meeting.participants_sync_failed", error=type(exc).__name__)


class CoreApiParticipantSink:
    def __init__(self, http: httpx.AsyncClient, core_api_url: str, worker_token: str) -> None:
        self._http = http
        self._url = core_api_url.rstrip("/") + PARTICIPANTS_PATH
        self._token = worker_token

    async def upsert(self, update: ParticipantsUpdate) -> None:
        response = await self._http.put(
            self._url,
            content=update.model_dump_json(),
            headers={"Authorization": f"Bearer {self._token}", "Content-Type": "application/json"},
            timeout=HTTP_TIMEOUT_S,
        )
        if response.status_code >= 300:
            raise httpx.HTTPStatusError(
                f"participants sync failed: {response.status_code}",
                request=response.request,
                response=response,
            )


class MemoryParticipantSink:
    """Fake sink for tests and offline replays."""

    def __init__(self) -> None:
        self.updates: list[ParticipantsUpdate] = []

    async def upsert(self, update: ParticipantsUpdate) -> None:
        self.updates.append(update)

    @property
    def latest(self) -> Sequence[ParticipantRecord]:
        return self.updates[-1].participants if self.updates else ()
