"""Scripted real meetings on Zoom, Teams and Google Meet (task 2.7, ADR 0040). NEVER run by default.

They send a real Recall.ai bot into a real meeting, which costs money and needs people in the call, so every
test is skipped unless `LIVE_TESTS=1` (hard rule 11) and the variables below are set. A human operator
follows the printed instructions (run with `-s`); the tests drive the bot through the public API of a
running stack and check states, leave reasons, events and the brief. The meeting URL is read from the
environment and never printed or logged (hard rule 12).

    cd apps/worker
    LIVE_TESTS=1 LIVE_MEETINGS_API_URL=http://localhost:8080 LIVE_MEETINGS_TOKEN=<editor JWT> \
      LIVE_MEETINGS_APP_ID=<app uuid> LIVE_MEETING_URL_ZOOM=<test meeting url> \
      uv run pytest -m live tests/live/test_meetings_live.py -s

Variables: `LIVE_MEETINGS_API_URL` (Gateway base URL), `LIVE_MEETINGS_TOKEN` (editor or higher, test
tenant), `LIVE_MEETINGS_APP_ID` (an app with a published map), `LIVE_MEETING_URL_ZOOM` / `_TEAMS` / `_MEET`
(one test meeting per platform you own; a platform without a URL is skipped). Optional:
`LIVE_MEETINGS_SLOW=1` adds the 10-minute lobby timeout test; `LIVE_MEETINGS_RELAY=1` adds the two-speaker
test (needs the Recall -> worker relay, BLOCKERS B-015). The full procedure and what to record:
docs/runbooks/meetings-live-tests.md.
"""

from __future__ import annotations

import asyncio
import os
import time
from collections.abc import AsyncIterator, Awaitable, Callable
from typing import Any

import httpx
import pytest

API = os.environ.get("LIVE_MEETINGS_API_URL", "").rstrip("/")
TOKEN = os.environ.get("LIVE_MEETINGS_TOKEN", "")
APP_ID = os.environ.get("LIVE_MEETINGS_APP_ID", "")
PLATFORMS = ("zoom", "teams", "meet")
REMOVED = {"bot_kicked_from_call", "bot_kicked_from_waiting_room", "removed_by_host", "removed_from_meeting"}
POLL_S = 3.0

pytestmark = [
    pytest.mark.live,
    pytest.mark.skipif(
        os.environ.get("LIVE_TESTS") != "1" or not (API and TOKEN and APP_ID),
        reason="needs LIVE_TESTS=1, LIVE_MEETINGS_API_URL, LIVE_MEETINGS_TOKEN and LIVE_MEETINGS_APP_ID",
    ),
]


def meeting_url(platform: str) -> str:
    url = os.environ.get(f"LIVE_MEETING_URL_{platform.upper()}", "")
    if not url:
        pytest.skip(f"LIVE_MEETING_URL_{platform.upper()} not set")
    return url


def operator(step: str) -> None:
    """Instructions for the person in the meeting (never contains the URL)."""
    print(f"\n>>> OPERATOR: {step}", flush=True)


@pytest.fixture
async def api() -> AsyncIterator[httpx.AsyncClient]:
    headers = {"Authorization": f"Bearer {TOKEN}"}
    async with httpx.AsyncClient(base_url=API, headers=headers, timeout=30) as client:
        yield client


async def create_bot(api: httpx.AsyncClient, platform: str) -> tuple[str, str]:
    response = await api.post(
        "/v1/meetings/bots", json={"meeting_url": meeting_url(platform), "app_id": APP_ID, "recording": False}
    )
    assert response.status_code == 201, (
        f"create bot: HTTP {response.status_code}"
    )  # body may echo input: not shown
    body = response.json()
    return str(body["meeting_bot_id"]), str(body["session_id"])


async def bot(api: httpx.AsyncClient, bot_id: str) -> dict[str, Any]:
    response = await api.get(f"/v1/meetings/bots/{bot_id}")
    response.raise_for_status()
    data: dict[str, Any] = response.json()
    return data


async def wait_for(
    check: Callable[[], Awaitable[Any]], what: str, timeout_s: float, seen: list[str] | None = None
) -> Any:
    deadline = time.monotonic() + timeout_s
    while time.monotonic() < deadline:
        value = await check()
        if value:
            return value
        await asyncio.sleep(POLL_S)
    raise AssertionError(f"timed out after {timeout_s:.0f} s waiting for {what} (states seen: {seen})")


async def wait_status(
    api: httpx.AsyncClient, bot_id: str, statuses: set[str], timeout_s: float, seen: list[str]
) -> dict[str, Any]:
    async def check() -> dict[str, Any] | None:
        current = await bot(api, bot_id)
        if not seen or seen[-1] != current["status"]:
            seen.append(current["status"])
        return current if current["status"] in statuses else None

    result: dict[str, Any] = await wait_for(check, f"status in {sorted(statuses)}", timeout_s, seen)
    return result


async def brief_outcome(api: httpx.AsyncClient, session_id: str, timeout_s: float = 300) -> str:
    async def check() -> str | None:
        response = await api.get(f"/v1/sessions/{session_id}")
        response.raise_for_status()
        brief = response.json().get("brief") or {}
        meeting = brief.get("meeting") if isinstance(brief, dict) else None
        return str(meeting["outcome"]) if isinstance(meeting, dict) and meeting.get("outcome") else None

    outcome: str = await wait_for(check, "the meeting brief", timeout_s)
    return outcome


async def session_events(api: httpx.AsyncClient, session_id: str) -> list[dict[str, Any]]:
    response = await api.get(f"/v1/sessions/{session_id}/events", params={"limit": 500})
    response.raise_for_status()
    data = response.json()
    items: list[Any] = (data.get("items") or data.get("events") or []) if isinstance(data, dict) else data
    return [e for e in items if isinstance(e, dict)]


@pytest.mark.parametrize("platform", PLATFORMS)
async def test_lobby_on_admit_then_remove(api: httpx.AsyncClient, platform: str) -> None:
    """Lobby ON: the bot waits in the lobby, is admitted, is removed; a brief follows."""
    bot_id, session_id = await create_bot(api, platform)
    seen: list[str] = []
    await wait_status(api, bot_id, {"waiting_room"}, 180, seen)
    operator(f"[{platform}] admit the bot from the lobby now")
    admitted = await wait_status(api, bot_id, {"in_call"}, 300, seen)
    assert admitted["admitted_at"]
    operator(f"[{platform}] check the chat shows the AI disclosure, then REMOVE the bot from the call")
    left = await wait_status(api, bot_id, {"left", "failed"}, 300, seen)
    assert left["status"] == "left" and left["leave_reason"] in REMOVED, left["leave_reason"]
    assert await brief_outcome(api, session_id) == "removed_by_host"


@pytest.mark.parametrize("platform", PLATFORMS)
async def test_lobby_off_joins_directly_and_leaves_on_request(api: httpx.AsyncClient, platform: str) -> None:
    """Lobby OFF: the bot goes straight to the call; pause, resume and leave through the API."""
    operator(f"[{platform}] make sure the meeting lets guests in without a lobby, and stay in the call")
    bot_id, session_id = await create_bot(api, platform)
    seen: list[str] = []
    await wait_status(api, bot_id, {"in_call"}, 180, seen)
    assert "waiting_room" not in seen, seen
    response = await api.post(f"/v1/meetings/bots/{bot_id}/pause")
    assert response.status_code == 202
    operator(f"[{platform}] the bot should say it will wait (pause); it must stay quiet when addressed now")
    await asyncio.sleep(10)
    assert (await api.post(f"/v1/meetings/bots/{bot_id}/resume")).status_code == 202
    left = (await api.post(f"/v1/meetings/bots/{bot_id}/leave")).json()
    assert left["status"] == "left" and left["leave_reason"] == "api_leave"
    operator(f"[{platform}] confirm the bot left the call within a few seconds")
    assert await brief_outcome(api, session_id) in {"completed", "not_admitted"}


@pytest.mark.skipif(
    os.environ.get("LIVE_MEETINGS_SLOW") != "1", reason="10+ minutes: set LIVE_MEETINGS_SLOW=1"
)
@pytest.mark.parametrize("platform", PLATFORMS)
async def test_lobby_timeout_leaves_and_still_produces_a_brief(api: httpx.AsyncClient, platform: str) -> None:
    bot_id, session_id = await create_bot(api, platform)
    seen: list[str] = []
    await wait_status(api, bot_id, {"waiting_room"}, 180, seen)
    operator(f"[{platform}] do NOT admit the bot; it should leave by itself after WAITING_ROOM_TIMEOUT_MIN")
    minutes = float(os.environ.get("WAITING_ROOM_TIMEOUT_MIN", "10"))
    left = await wait_status(api, bot_id, {"left"}, minutes * 60 + 180, seen)
    assert left["leave_reason"] == "waiting_room_timeout"
    assert await brief_outcome(api, session_id) == "waiting_room_timeout"


@pytest.mark.skipif(
    os.environ.get("LIVE_MEETINGS_RELAY") != "1", reason="needs the Recall -> worker relay (B-015)"
)
@pytest.mark.parametrize("platform", PLATFORMS)
async def test_two_speakers_at_once_are_both_answered(api: httpx.AsyncClient, platform: str) -> None:
    """Two people address the agent at the same time; both questions are answered in turn."""
    operator(f"[{platform}] lobby off; two people join with their own audio")
    bot_id, session_id = await create_bot(api, platform)
    agent = (await wait_status(api, bot_id, {"in_call"}, 180, []))["bot_name"]
    operator(
        f"[{platform}] wait for the spoken disclosure, then speaker 1 says '{agent}, how do I create an "
        f"invoice?' and speaker 2 at the same moment says '{agent}, what reports are there?'"
    )
    await asyncio.sleep(90)
    events = await session_events(api, session_id)
    heard = {e["payload"].get("participant_id") for e in events if e.get("type") == "utterance.final"
             and e.get("actor") == "participant"}  # fmt: skip
    addressed = [
        e for e in events if e.get("type") == "meeting.addressed_check" and e["payload"].get("addressed")
    ]
    assert len(heard - {None}) >= 2, "expected utterances from two participants"
    assert len(addressed) >= 2, "expected both questions to be addressed"
    assert (await api.post(f"/v1/meetings/bots/{bot_id}/leave")).status_code == 200
