"""Explore worker lifecycle (`MODE=explore`, ADR 0043): one job per process, like a session worker.

Hard rule 6 holds for jobs too (one job, one browser context, then exit):

connect -> declare `worker.<id>` -> join `workers:explore:<region>` -> wait for one `AssignExplore` (ready
heartbeat every 5 s) -> leave the pool -> read the job spec from Core.Api with the job token -> run the
explorer (or the playbook replay) -> report progress while it runs -> upload the draft map -> final update
(succeeded or failed with a code) -> exit. Screenshots go to the object store (`screens.ObjectStoreScreens`).
"""

from __future__ import annotations

import asyncio
import contextlib
import tempfile
import uuid
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Protocol

import httpx
import structlog

from demo_agent import contracts as c
from demo_agent.explore.models import ExploreProgress
from demo_agent.explore.reporter import JobApi, JobApiError, ProgressReporter, make_update
from demo_agent.explore.run import ExploreJob, ExploreOutcome, run_explore, run_replay
from demo_agent.explore.screens import ObjectStoreScreens
from demo_agent.providers.llm import LlmProvider
from demo_agent.providers.object_store import ObjectStore
from demo_agent.providers.secrets import LoginCredential, SecretNotFoundError, SecretStore
from demo_agent.session.registry import WorkerRegistry

log = structlog.get_logger(__name__)

HEARTBEAT_S = 5.0
CONNECT_TIMEOUT_S = 20.0
REPORT_TIMEOUT_S = 30.0


class ExploreBus(Protocol):
    async def listen_for_explore(self, worker_id: str) -> asyncio.Queue[c.AssignExplore]: ...

    async def stop_listening(self) -> None: ...

    async def close(self) -> None: ...


ExploreFn = Callable[..., Awaitable[ExploreOutcome]]
ReplayFn = Callable[..., Awaitable[Any]]


class JobFailedError(RuntimeError):
    """A job step failed; `code` is reported to Core.Api, the message never holds page text or secrets."""

    def __init__(self, code: str, reason: str) -> None:
        super().__init__(f"{code}: {reason}")
        self.code = code


@dataclass
class ExploreWorkerDeps:
    bus: ExploreBus
    registry: WorkerRegistry
    http: httpx.AsyncClient
    store: ObjectStore
    secrets: SecretStore
    core_api_url: str
    connect: Callable[[], Awaitable[None]]
    llm: LlmProvider | None = None
    fast_model: str = ""
    strong_model: str = ""
    explore: ExploreFn = run_explore
    replay: ReplayFn = run_replay
    out_dir: Path | None = None
    heartbeat_s: float = HEARTBEAT_S
    report_interval_s: float = 5.0
    closers: Sequence[Callable[[], Awaitable[None]]] = field(default_factory=tuple)


class ExploreWorker:
    def __init__(self, deps: ExploreWorkerDeps) -> None:
        self._d = deps
        self._stop = asyncio.Event()

    def request_stop(self) -> None:
        """SIGTERM: leave the pool if no job was taken yet (a running job finishes and reports)."""
        self._stop.set()

    async def run(self) -> int:
        d = self._d
        try:
            try:
                await asyncio.wait_for(d.connect(), CONNECT_TIMEOUT_S)
                inbox = await d.bus.listen_for_explore(d.registry.worker_id)
                await d.registry.mark_ready()
            except Exception as exc:
                log.error("explore_worker.start_failed", reason=type(exc).__name__)
                return 1
            log.info("explore_worker.ready", worker_id=d.registry.worker_id, region=d.registry.region)
            assignment = await self._wait_for_job(inbox)
            await self._quietly(d.registry.leave_pool())
            await self._quietly(d.bus.stop_listening())
            if assignment is None:
                return 0
            return await self.serve(assignment)
        finally:
            await self._quietly(d.registry.remove())
            await self._quietly(d.bus.close())
            for close in d.closers:
                await self._quietly(close())

    async def _wait_for_job(self, inbox: asyncio.Queue[c.AssignExplore]) -> c.AssignExplore | None:
        while not self._stop.is_set():
            try:
                return await asyncio.wait_for(inbox.get(), self._d.heartbeat_s)
            except TimeoutError:
                await self._quietly(self._d.registry.refresh_ready())
        return None

    async def serve(self, assignment: c.AssignExplore) -> int:
        """Run one job end to end; 0 when it succeeded, 1 when it failed (and was reported as failed)."""
        d = self._d
        job_id = assignment.job_id
        api = JobApi(d.http, d.core_api_url, assignment.worker_token, job_id)
        log.info("explore_worker.job_started", job_id=str(job_id), tenant_id=str(assignment.tenant_id))
        busy = asyncio.create_task(self._busy_heartbeat(str(job_id)))
        try:
            job = await self._job(api, assignment)
            await api.send(make_update(job_id, "running", ExploreProgress(max_pages=job.max_pages)))
            credential = await self._credential(job)
            if job.kind == "playbook_replay":
                return await self._replay(api, job, credential)
            return await self._explore(api, job, credential)
        except Exception as exc:
            code = exc.code if isinstance(exc, JobFailedError) else "EXPLORE_FAILED"
            reason = str(exc) if isinstance(exc, JobFailedError) else f"{code}: {type(exc).__name__}"
            log.error("explore_worker.job_failed", job_id=str(job_id), code=code)
            await self._final(api, make_update(job_id, "failed", error=reason))
            return 1
        finally:
            busy.cancel()
            with contextlib.suppress(asyncio.CancelledError):
                await busy

    async def _job(self, api: JobApi, assignment: c.AssignExplore) -> ExploreJob:
        try:
            job = await api.fetch_job()
        except JobApiError as exc:
            raise JobFailedError("CONTEXT_FAILED", f"CONTEXT_FAILED: {exc}") from None
        if job.tenant_id != str(assignment.tenant_id) or job.app_id != str(assignment.app_id):
            raise JobFailedError(
                "INVALID_ASSIGNMENT", "INVALID_ASSIGNMENT: the job spec does not match the assignment"
            )
        return job

    async def _credential(self, job: ExploreJob) -> LoginCredential | None:
        if not job.credential_ref:
            return None
        try:
            return await self._d.secrets.get_login(job.credential_ref)
        except (SecretNotFoundError, OSError, ValueError):
            raise JobFailedError(
                "CREDENTIAL_MISSING", "CREDENTIAL_MISSING: no login credential for the app"
            ) from None

    async def _explore(self, api: JobApi, job: ExploreJob, credential: LoginCredential | None) -> int:
        d = self._d
        job_id = uuid.UUID(job.job_id)
        reporter = ProgressReporter(api, interval_s=d.report_interval_s)
        reporting = asyncio.create_task(reporter.run())
        screens = ObjectStoreScreens(d.store, uuid.UUID(job.tenant_id), job_id)
        out_dir = d.out_dir or Path(tempfile.mkdtemp(prefix="demo-explore-"))
        try:
            outcome = await d.explore(
                job,
                out_dir,
                credential=credential,
                llm=d.llm,
                fast_model=d.fast_model,
                strong_model=d.strong_model,
                progress_sink=reporter.sink,
                screens=screens,
            )
        finally:
            reporting.cancel()
            with contextlib.suppress(asyncio.CancelledError):
                await reporting
        result = {
            "stats": outcome.stats.model_dump(mode="json"),
            "diff": outcome.diff.model_dump(mode="json") if outcome.diff else None,
            "diff_summary": outcome.diff.summary() if outcome.diff else None,
            "screenshots": {"uploaded": screens.uploaded, "failed": screens.failed},
        }
        try:
            draft_id = await api.upload_draft(outcome.draft.as_json())
        except JobApiError as exc:
            await self._final(
                api,
                make_update(
                    job_id, "failed", outcome.progress, result=result, error=f"DRAFT_REJECTED: {exc}"
                ),
            )
            return 1
        await self._final(
            api, make_update(job_id, "succeeded", outcome.progress, result=result, draft_map_id=draft_id)
        )
        log.info("explore_worker.job_done", job_id=job.job_id, pages=outcome.stats.pages_visited)
        return 0

    async def _replay(self, api: JobApi, job: ExploreJob, credential: LoginCredential | None) -> int:
        report = await self._d.replay(job, credential=credential)
        result = {**report.model_dump(mode="json"), "broken": list(report.broken)}
        await self._final(api, make_update(uuid.UUID(job.job_id), "succeeded", result=result))
        log.info("explore_worker.replay_done", job_id=job.job_id, broken=len(report.broken))
        return 0

    async def _final(self, api: JobApi, update: c.ExploreJobUpdate) -> None:
        try:
            sent = await asyncio.wait_for(api.send(update), REPORT_TIMEOUT_S)
        except TimeoutError:
            sent = False
        if not sent:  # Core.Api's sweep fails the job after 10 minutes without a report
            log.error("explore_worker.final_update_lost", job_id=str(update.job_id))

    async def _busy_heartbeat(self, job_id: str) -> None:
        while True:
            await self._quietly(self._d.registry.mark_busy(job_id))
            await asyncio.sleep(self._d.heartbeat_s)

    @staticmethod
    async def _quietly(step: Awaitable[Any]) -> None:
        try:
            await asyncio.wait_for(step, 5.0)
        except Exception as exc:  # cleanup and heartbeats never fail the job
            log.warning("explore_worker.step_failed", reason=type(exc).__name__)
