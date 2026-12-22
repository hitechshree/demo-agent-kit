"""An explore worker's calls to Core.Api with its job token (ADR 0043).

`GET /internal/v1/worker/explore-job` (the job spec), `POST .../updates` (`ExploreJobUpdate`: status,
progress, result, error) and `POST .../draft` (the draft map in the import format, which becomes the app's
next draft map version). The token is never logged; errors carry the status code or exception type only.
"""

from __future__ import annotations

import asyncio
import time
import uuid
from collections.abc import Callable
from datetime import UTC, datetime
from typing import Any

import httpx
import structlog
from pydantic import ValidationError

from demo_agent import contracts as c
from demo_agent.explore.models import ExploreProgress
from demo_agent.explore.run import ExploreJob
from demo_agent.session.ids import uuid7

log = structlog.get_logger(__name__)

JOB_PATH = "/internal/v1/worker/explore-job"
UPDATES_PATH = JOB_PATH + "/updates"
DRAFT_PATH = JOB_PATH + "/draft"
TIMEOUT_S = 10.0
MAX_JOB_BYTES = 4 * 1024 * 1024
RETRY_DELAYS_S = (0.5, 1.0, 2.0)
MAX_ERROR_CHARS = 500


class JobApiError(RuntimeError):
    """A job API call failed; the message never contains the token."""


def make_update(
    job_id: uuid.UUID,
    status: str,
    progress: ExploreProgress | None = None,
    *,
    result: dict[str, Any] | None = None,
    error: str | None = None,
    draft_map_id: uuid.UUID | None = None,
) -> c.ExploreJobUpdate:
    """Build an `ExploreJobUpdate` (`summarizing` is reported as `running`)."""
    wire_progress = (
        c.ExploreJobProgress(
            pages_visited=progress.pages_visited,
            patterns_found=progress.patterns_found,
            pages_queued=progress.pages_queued,
            eta_seconds=progress.eta_seconds,
            pages_per_hour=progress.pages_per_hour,
            max_pages=progress.max_pages,
        )
        if progress is not None
        else None
    )
    return c.ExploreJobUpdate(
        message_id=uuid7(),
        sent_at=datetime.now(UTC),
        schema_version=1,
        job_id=job_id,
        status=c.ExploreJobStatus(status),
        progress=wire_progress,
        result=result,
        error=error[:MAX_ERROR_CHARS] if error is not None else None,
        draft_map_id=draft_map_id,
    )


class JobApi:
    def __init__(self, http: httpx.AsyncClient, core_api_url: str, token: str, job_id: uuid.UUID) -> None:
        self._http = http
        self._base = core_api_url.rstrip("/")
        self._headers = {"Authorization": f"Bearer {token}"}
        self.job_id = job_id

    async def fetch_job(self) -> ExploreJob:
        try:
            response = await self._http.get(self._base + JOB_PATH, headers=self._headers, timeout=TIMEOUT_S)
        except httpx.HTTPError as exc:
            raise JobApiError(f"core api unreachable: {type(exc).__name__}") from None
        if response.status_code != 200:
            raise JobApiError(f"core api answered {response.status_code}")
        if len(response.content) > MAX_JOB_BYTES:
            raise JobApiError("job spec too large")
        try:
            job = ExploreJob.model_validate_json(response.content)
        except ValidationError:
            raise JobApiError("job spec malformed") from None
        if job.job_id != str(self.job_id):
            raise JobApiError("job spec is for another job")
        return job

    async def send(self, update: c.ExploreJobUpdate) -> bool:
        """Post one update, retried on network errors and 5xx; never raises. False when it was not taken."""
        body = update.model_dump_json(exclude_none=True)
        for attempt, delay in enumerate((*RETRY_DELAYS_S, None)):
            try:
                response = await self._http.post(
                    self._base + UPDATES_PATH,
                    content=body,
                    headers={**self._headers, "Content-Type": "application/json"},
                    timeout=TIMEOUT_S,
                )
            except httpx.HTTPError as exc:
                reason = type(exc).__name__
            else:
                if response.status_code == 204:
                    return True
                if response.status_code < 500:
                    log.warning(
                        "explore.update_refused", job_id=str(self.job_id), status=response.status_code
                    )
                    return False
                reason = f"http {response.status_code}"
            log.warning("explore.update_failed", job_id=str(self.job_id), attempt=attempt + 1, reason=reason)
            if delay is None:
                return False
            await asyncio.sleep(delay)
        return False  # pragma: no cover - the loop always returns

    async def upload_draft(self, document: dict[str, Any]) -> uuid.UUID:
        try:
            response = await self._http.post(
                self._base + DRAFT_PATH, json=document, headers=self._headers, timeout=TIMEOUT_S * 3
            )
        except httpx.HTTPError as exc:
            raise JobApiError(f"core api unreachable: {type(exc).__name__}") from None
        if response.status_code != 201:
            raise JobApiError(f"draft refused: {response.status_code}")
        try:
            return uuid.UUID(str(response.json()["map_id"]))
        except (ValueError, KeyError, TypeError):
            raise JobApiError("draft answer malformed") from None


class ProgressReporter:
    """Progress sink for the crawler plus a loop that posts it (ADR 0043).

    The sink only keeps the newest snapshot (it is called synchronously by the crawler). `run` posts it every
    `interval_s` when it changed, and at least every `keepalive_s` anyway, so Core.Api can tell a slow job
    (summaries, a slow model) from a dead worker (its sweep fails jobs silent for 10 minutes).
    """

    def __init__(
        self,
        api: JobApi,
        *,
        interval_s: float = 5.0,
        keepalive_s: float = 30.0,
        clock: Callable[[], float] = time.monotonic,
    ) -> None:
        self._api = api
        self._interval = interval_s
        self._keepalive = keepalive_s
        self._clock = clock
        self._latest: ExploreProgress | None = None
        self._sent: ExploreProgress | None = None
        self._sent_at = clock()
        self.posted = 0

    @property
    def latest(self) -> ExploreProgress | None:
        return self._latest

    def sink(self, progress: ExploreProgress) -> None:
        self._latest = progress

    async def tick(self) -> bool:
        """Post the newest snapshot if it changed or the keepalive is due; True when something was posted."""
        progress = self._latest
        due = self._clock() - self._sent_at >= self._keepalive
        if progress is None or (progress == self._sent and not due):
            return False
        if progress.status in ("succeeded", "failed"):
            return False  # the final update is sent by the worker, with the result
        await self._api.send(make_update(self._api.job_id, "running", progress))
        self._sent, self._sent_at = progress, self._clock()
        self.posted += 1
        return True

    async def run(self) -> None:
        while True:
            await asyncio.sleep(self._interval)
            await self.tick()
