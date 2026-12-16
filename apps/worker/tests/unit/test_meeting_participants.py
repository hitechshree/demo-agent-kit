"""Task 2.3: participant tracking, talk time, rep detection and the Core.Api sync."""

from __future__ import annotations

import json
from datetime import UTC, datetime

import httpx
import pytest
import respx

from demo_agent.meeting.events import Participant, Utterance
from demo_agent.meeting.fake_transport import VirtualClock
from demo_agent.meeting.participants import (
    MAX_PARTICIPANTS,
    PARTICIPANTS_PATH,
    CoreApiParticipantSink,
    MemoryParticipantSink,
    ParticipantsUpdate,
    ParticipantSync,
    ParticipantTracker,
)

T0 = datetime(2026, 12, 16, 10, 0, tzinfo=UTC)


def tracker(reps: tuple[str, ...] = ()) -> ParticipantTracker:
    return ParticipantTracker("bot", rep_emails=reps, now_utc=lambda: T0)


def test_join_speak_leave_and_talk_time() -> None:
    t = tracker(reps=("Sam@Tenant.com",))
    t.joined(Participant("bot", "Eva"))  # the bot is never a participant row
    t.joined(Participant("1", "Priya", is_host=True))
    t.joined(Participant("2", "Sam", email="sam@tenant.com"))
    t.spoke(Utterance("1", "Priya", "hello there", duration_ms=1500))
    t.spoke(Utterance("1", "Priya", "one two three four five"))  # no timings: 400 ms per word
    t.spoke(Utterance("3", "Tom", "late joiner without a join event"))
    t.spoke(Utterance("bot", "Eva", "ignored"))
    assert t.humans_present == 3 and t.seen_anyone
    assert t.talk_time_s("1") == round(3.5) and t.turns("1") == 2
    assert t.turns("3") == 1 and t.talk_time_s("missing") == 0 and t.turns("missing") == 0
    assert t.is_rep("1") and t.is_rep("2") and not t.is_rep("3") and not t.is_rep("missing")
    t.left("2")
    t.left("2")
    t.left("missing")
    assert t.humans_present == 2
    t.joined(Participant("2", "Sam R"))  # rejoin updates the name and presence
    assert t.humans_present == 3
    snap = t.snapshot()
    assert not t.dirty
    rows = {r.provider_participant_id: r for r in snap.participants}
    assert rows["2"].display_name == "Sam R" and rows["1"].is_host and rows["1"].talk_time_s == 4
    assert rows["1"].first_seen_at == T0


def test_tracker_caps_participants() -> None:
    t = tracker()
    for i in range(MAX_PARTICIPANTS + 5):
        t.joined(Participant(str(i), f"P{i}"))
    t.spoke(Utterance("overflow", "X", "hi"))
    assert len(t.snapshot().participants) == MAX_PARTICIPANTS


class FailingSink:
    def __init__(self) -> None:
        self.calls = 0

    async def upsert(self, update: ParticipantsUpdate) -> None:
        self.calls += 1
        raise RuntimeError("down")


async def test_sync_is_debounced_and_flushes_at_the_end() -> None:
    clock = VirtualClock()
    t = tracker()
    sink = MemoryParticipantSink()
    sync = ParticipantSync(t, sink, interval_s=5, clock=clock)
    sync.maybe_sync()  # nothing changed
    t.joined(Participant("1", "Priya"))
    sync.maybe_sync()
    await sync.flush()
    assert len(sink.updates) == 1
    t.joined(Participant("2", "Tom"))
    sync.maybe_sync()  # within the interval: waits
    await sync.flush()  # ...but the end flushes
    assert [r.provider_participant_id for r in sink.latest] == ["1", "2"]
    clock.advance(6)
    t.left("1")
    sync.maybe_sync()
    await sync.flush()
    assert len(sink.updates) == 3 and MemoryParticipantSink().latest == ()


async def test_sync_failure_keeps_rows_dirty() -> None:
    t = tracker()
    sink = FailingSink()
    sync = ParticipantSync(t, sink)
    t.joined(Participant("1", "Priya"))
    await sync.flush()
    assert sink.calls == 1 and t.dirty


@respx.mock
async def test_core_api_sink_puts_rows_with_the_worker_token() -> None:
    route = respx.put("http://core-api:8080" + PARTICIPANTS_PATH).mock(return_value=httpx.Response(204))
    t = tracker()
    t.joined(Participant("1", "Priya", email="p@acme.com"))
    async with httpx.AsyncClient() as http:
        sink = CoreApiParticipantSink(http, "http://core-api:8080/", "jwt")
        await sink.upsert(t.snapshot())
        request = route.calls.last.request
        assert request.headers["Authorization"] == "Bearer jwt"
        body = json.loads(request.content)
        assert body["participants"][0]["email"] == "p@acme.com"
        assert body["participants"][0]["first_seen_at"].startswith("2026-12-16T10:00:00")
        route.mock(return_value=httpx.Response(409))
        with pytest.raises(httpx.HTTPStatusError):
            await sink.upsert(t.snapshot())
