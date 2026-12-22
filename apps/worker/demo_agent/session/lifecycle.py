"""Worker lifecycle (04-worker.md section 1): starting -> warming -> ready -> assigned -> live -> ending ->
exited.

Every budget in `Timings` is enforced with a timeout. One worker serves exactly one session and then exits
(hard
rule 6); the container is restarted by compose (`restart: always`) or replaced by the Orchestrator.
Failures before `live` report an `error` event and SessionCompleted(`worker_error`) and exit 1; after `live`
starts,
the session always goes through `ending` so artefacts and usage are reported.
"""

from __future__ import annotations

import asyncio
import contextlib
import os
import sys
import time
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from typing import Any, Protocol, cast
from uuid import UUID

import httpx
import structlog
from playwright.async_api import Page

from demo_agent.agent import prompts
from demo_agent.browser.executor import ActionExecutor
from demo_agent.browser.guardrails import Guardrails
from demo_agent.browser.login import LoginFailedError, login, needs_login, sign_in
from demo_agent.browser.runtime import BrowserRuntime
from demo_agent.contracts.models import (
    AssignSession,
    EndReason,
    EventActor,
    RunTestJob,
    SessionChannel,
    SessionCompleted,
    SessionEventType,
    WorkerHeartbeat,
    WorkerState,
)
from demo_agent.explore.test_jobs import TestJobOutcome, handle_test_job, report_stopping
from demo_agent.knowledge.map_client import ProductMap
from demo_agent.meeting import readability
from demo_agent.providers.object_store import ObjectStore
from demo_agent.providers.secrets import SecretNotFoundError, SecretStore
from demo_agent.session.artefacts import ArtefactRefs, upload_artefacts
from demo_agent.session.browser_watch import BrowserWatch
from demo_agent.session.bus import Bus, WorkerMessage
from demo_agent.session.context import ContextError, InvalidRulesError, SessionContext, fetch_context
from demo_agent.session.costs import PriceTable, UsageMeter
from demo_agent.session.events import EventBatcher
from demo_agent.session.ids import uuid7
from demo_agent.session.live import CLOSING_LINE, AgentHost, SessionSignals, watch_session
from demo_agent.session.live_agent import AgentSetup
from demo_agent.session.recovery import IdleTracker
from demo_agent.session.registry import WorkerRegistry
from demo_agent.session.reset import ResetFailedError, reset_sandbox
from demo_agent.session.state import ALLOWED, Phase, StateMachine, Timings
from demo_agent.session.storage_state import StateCipher, StorageStateCache

log = structlog.get_logger(__name__)

EventSink = Callable[[str, dict[str, Any]], None]

STEP_TIMEOUT_S = 5.0
# A test job must finish well inside Core.Api's 5-minute result window (ADR 0041).
TEST_JOB_TIMEOUT_S = 240.0


async def _guarded[T](step: str, work: Awaitable[T], timeout_s: float | None) -> T | None:
    """One ending step: a failure or hang is logged and skipped, never stops the session from completing."""
    try:
        return await asyncio.wait_for(work, timeout_s)
    except Exception as exc:
        log.warning("session.ending_step_failed", step=step, reason=type(exc).__name__)
        return None


class BrowserHost(Protocol):
    @property
    def version(self) -> str: ...

    async def start(self, headless: bool = True) -> Any: ...

    async def close(self) -> None: ...


class SessionRuntime(Protocol):
    async def start(
        self,
        headless: bool = True,
        display: str | None = None,
        *,
        host: Any = None,
        storage_state: dict[str, Any] | None = None,
        record_dir: Path | None = None,
    ) -> Page: ...

    async def restart_context(self, storage_state: dict[str, Any] | None = None) -> Page: ...

    async def storage_state(self) -> dict[str, Any]: ...

    async def start_recording(self, record_dir: Path) -> Page: ...

    def video_path(self) -> Awaitable[Path | None]: ...

    async def close(self) -> None: ...

    @property
    def page(self) -> Page: ...


class MediaRunner(Protocol):
    signals: SessionSignals
    idle: IdleTracker

    async def join(self, page: Any) -> None: ...

    async def say(self, text: str) -> None: ...

    async def leave(self) -> None: ...


RuntimeFactory = Callable[[ProductMap, Guardrails, EventSink], SessionRuntime]
RunnerFactory = Callable[[AssignSession, SessionContext], MediaRunner]


class SessionFailedError(RuntimeError):
    """Session start failed; `code` is the ErrorCode-style reason reported in the `error` event."""

    def __init__(self, code: str, detail: str) -> None:
        super().__init__(detail)
        self.code = code


@dataclass
class WorkerDeps:
    bus: Bus
    registry: WorkerRegistry
    host: BrowserHost
    runtime_factory: RuntimeFactory
    runner_factory: RunnerFactory
    secrets: SecretStore
    http: httpx.AsyncClient
    store: ObjectStore
    core_api_url: str
    connect: Callable[[], Awaitable[None]]
    cache: StorageStateCache | None = None
    cipher: StateCipher | None = None
    prices: PriceTable | None = None
    warmups: Sequence[Callable[[], Awaitable[None]]] = ()
    timings: Timings = field(default_factory=Timings)
    headless: bool = True
    record_dir: Path | None = None
    build_sha: str = "dev"
    allow_private_hooks: bool = False
    closers: Sequence[Callable[[], Awaitable[None]]] = ()
    # Runs one RunTestJob and reports it (ADR 0041); None = `handle_test_job` with own secrets and http.
    test_job_handler: Callable[[RunTestJob], Awaitable[TestJobOutcome]] | None = None


class ProcessStats:
    """CPU % since the previous sample and resident MB (Linux /proc; 0 elsewhere), for heartbeats."""

    def __init__(self) -> None:
        self._last = (time.process_time(), time.monotonic())

    def sample(self) -> tuple[float, float]:
        cpu_now, wall_now = time.process_time(), time.monotonic()
        cpu_before, wall_before = self._last
        self._last = (cpu_now, wall_now)
        cpu = (cpu_now - cpu_before) / max(wall_now - wall_before, 1e-6) * 100
        mem_mb = 0.0
        with contextlib.suppress(OSError, ValueError, IndexError):
            for line in Path("/proc/self/status").read_text().splitlines():
                if line.startswith("VmRSS:"):
                    mem_mb = int(line.split()[1]) / 1024
        return round(max(0.0, min(cpu, 100.0 * (os.cpu_count() or 1))), 1), round(mem_mb, 1)


class Worker:
    def __init__(self, deps: WorkerDeps) -> None:
        self._d = deps
        self.state = StateMachine()
        self._stop = asyncio.Event()
        self._session_id: UUID | None = None
        self._heartbeat_state = WorkerState.warming
        self._heartbeat_task: asyncio.Task[None] | None = None
        self._runtime: SessionRuntime | None = None
        self._runner: MediaRunner | None = None
        self._events: EventBatcher | None = None
        self._usage = UsageMeter()
        self._stats = ProcessStats()
        self.completed: SessionCompleted | None = None
        self._crashed = False

    def request_stop(self) -> None:
        """SIGTERM: in `ready` leave the pool and exit; in `live` end the session after the grace period."""
        self._stop.set()

    async def run(self) -> int:
        try:
            await self._starting()
            await self._warming()
            assignment = await self._ready()
            if isinstance(assignment, RunTestJob):
                await self._run_test_job(assignment)
            elif assignment is not None:
                await self._serve(assignment)
        except SessionFailedError as exc:
            log.error("worker.failed", phase=self.state.phase.value, code=exc.code)
            self._mark_failed()
        except Exception as exc:  # a bug or unexpected dependency error: never leave a half-alive process
            log.exception("worker.crashed", phase=self.state.phase.value, reason=type(exc).__name__)
            self._mark_failed()
        finally:
            await self._shutdown()
        return 1 if self._crashed else self.state.exit_code

    def _mark_failed(self) -> None:
        if Phase.FAILED in ALLOWED[self.state.phase]:
            self.state.go(Phase.FAILED)
        elif self.state.phase is not Phase.FAILED:
            self._crashed = True

    # ----- phases -----

    async def _starting(self) -> None:
        try:
            await asyncio.wait_for(self._d.connect(), self._d.timings.connect_s)
        except Exception as exc:
            raise SessionFailedError("CONNECT_FAILED", type(exc).__name__) from None
        self.state.go(Phase.WARMING)

    async def _warming(self) -> None:
        async def warm() -> None:
            await self._d.host.start(headless=self._d.headless)
            for warmup in self._d.warmups:
                try:
                    await warmup()
                except Exception as exc:  # warm-ups only save latency later; a failure is not fatal
                    log.warning("worker.warmup_failed", reason=type(exc).__name__)

        self._heartbeat_task = asyncio.create_task(self._heartbeat_loop(), name="heartbeat")
        try:
            await asyncio.wait_for(warm(), self._d.timings.warm_s)
        except Exception as exc:
            raise SessionFailedError("WARM_FAILED", type(exc).__name__) from None
        self.state.go(Phase.READY)

    async def _ready(self) -> WorkerMessage | None:
        inbox = await self._d.bus.listen_for_assignment(self._d.registry.worker_id)
        self._heartbeat_state = WorkerState.ready
        await self._d.registry.mark_ready()
        await self._send_heartbeat()
        get = asyncio.create_task(inbox.get())
        stop = asyncio.create_task(self._stop.wait())
        done, _ = await asyncio.wait({get, stop}, return_when=asyncio.FIRST_COMPLETED)
        for task in (get, stop):
            if task not in done:
                task.cancel()
        await self._d.bus.stop_listening()
        await self._d.registry.leave_pool()
        if get not in done:
            if inbox.empty():
                log.info("worker.stopped_while_ready")
                self.state.go(Phase.EXITED)
                return None
            # The assignment arrived as SIGTERM won: it was acked, so close the session, never drop it.
            late = inbox.get_nowait()
            if isinstance(late, RunTestJob):
                await report_stopping(self._d.http, self._d.core_api_url, late)
                raise SessionFailedError("WORKER_STOPPING", "stopped while a test job arrived")
            self._begin(late)
            await self._fail_bounded(late, "WORKER_STOPPING", time.monotonic())
            raise SessionFailedError("WORKER_STOPPING", "stopped while an assignment arrived")
        assignment = get.result()
        if isinstance(assignment, RunTestJob):
            self._heartbeat_state = WorkerState.busy
            self.state.go(Phase.ASSIGNED)
        else:
            self._begin(assignment)
        await self._send_heartbeat()
        return assignment

    async def _run_test_job(self, job: RunTestJob) -> None:
        """One test job instead of a session (ADR 0041); the worker exits afterwards like after a session."""
        handler = self._d.test_job_handler or (
            lambda message: handle_test_job(message, self._d.secrets, self._d.http, self._d.core_api_url)
        )
        self.state.go(Phase.LIVE)
        try:
            await asyncio.wait_for(handler(job), TEST_JOB_TIMEOUT_S)
        except Exception as exc:  # timeout or a bug: Core.Api marks the job failed when no result comes
            log.error("test_job.crashed", job_id=str(job.job_id), reason=type(exc).__name__)
        self.state.go(Phase.ENDING)
        self.state.go(Phase.EXITED)

    def _begin(self, assignment: AssignSession) -> None:
        self._session_id = assignment.session_id
        self._heartbeat_state = WorkerState.busy
        self.state.go(Phase.ASSIGNED)
        self._events = EventBatcher(
            assignment.session_id,
            assignment.tenant_id,
            self._d.bus.publish_events,
            self._d.timings.event_flush_s,
        )
        self._events.start()

    async def _serve(self, assignment: AssignSession) -> None:
        log.info(
            "session.assigned", session_id=str(assignment.session_id), tenant_id=str(assignment.tenant_id)
        )
        started = time.monotonic()
        try:
            context = await asyncio.wait_for(self._prepare(assignment), self._d.timings.assign_s)
        except Exception as exc:
            if isinstance(exc, SessionFailedError):
                code = exc.code
            elif isinstance(exc, TimeoutError):
                code = "ASSIGN_TIMEOUT"
            else:
                log.exception("session.start_crashed", reason=type(exc).__name__)
                code = "START_FAILED"
            await self._fail_bounded(assignment, code, started)
            raise SessionFailedError(code, "session start failed") from None
        self.state.go(Phase.LIVE)
        start_ms = round((time.monotonic() - started) * 1000)
        try:
            reason = await self._live(assignment, context, start_ms)
        except Exception as exc:  # the session still ends cleanly: artefacts, usage and SessionCompleted
            log.exception("session.live_crashed", reason=type(exc).__name__)
            reason = EndReason.worker_error
        self.state.go(Phase.ENDING)
        try:
            await asyncio.wait_for(self._ending(assignment, reason, started), self._d.timings.ending_s)
        except Exception as exc:  # timeout or a bug: SessionCompleted is still sent, without artefacts
            log.error(
                "session.ending_failed", session_id=str(assignment.session_id), reason=type(exc).__name__
            )
            if self.completed is None:
                await self._complete(assignment, reason, started, ArtefactRefs())
        self.state.go(Phase.EXITED)

    async def _prepare(self, a: AssignSession) -> SessionContext:
        if not a.worker_token:
            raise SessionFailedError("INVALID_ASSIGNMENT", "assignment has no worker token")
        try:
            context = await fetch_context(self._d.http, self._d.core_api_url, a.worker_token)
        except ContextError as exc:
            raise SessionFailedError("CONTEXT_FAILED", str(exc)) from None
        if (
            context.session.id != a.session_id
            or context.app.id != a.app_id
            or context.map.id != a.map_version_id
        ):
            raise SessionFailedError("INVALID_ASSIGNMENT", "assignment and session context disagree")
        product_map = self._product_map(a, context)
        try:
            credential = await self._d.secrets.get_login(a.credential_ref)
        except SecretNotFoundError:
            raise SessionFailedError("CREDENTIAL_MISSING", "credential not found") from None
        try:
            await reset_sandbox(
                context.app.reset_method,
                context.app.reset_hook_url,
                self._d.http,
                allow_private=self._d.allow_private_hooks,
            )
        except ResetFailedError as exc:
            raise SessionFailedError("RESET_FAILED", str(exc)) from None
        guard = Guardrails(
            product_map.forbidden, product_map.url_allowlist, product_map.base_url, a.channel.value
        )
        runtime = self._d.runtime_factory(product_map, guard, self._on_browser_event)
        self._runtime = runtime
        await runtime.start(headless=self._d.headless, host=self._d.host)
        version = self._d.cipher.credential_version(a.credential_ref, credential) if self._d.cipher else ""
        try:
            await sign_in(runtime, product_map, credential, self._d.cache, a.app_id, version)
        except LoginFailedError:
            raise SessionFailedError("LOGIN_FAILED", "login failed") from None
        finally:
            del credential
        if self._d.record_dir is not None and context.tenant.recording_enabled:
            await runtime.start_recording(self._d.record_dir)
        runner = self._d.runner_factory(a, context)
        self._runner = runner
        try:
            await runner.join(runtime.page)
        except Exception as exc:
            raise SessionFailedError("MEDIA_FAILED", type(exc).__name__) from None
        if isinstance(runner, AgentHost):
            try:
                await runner.start_agent(await self._agent_setup(a, context, product_map, guard, runtime))
            except Exception as exc:
                log.exception("session.agent_start_failed", reason=type(exc).__name__)
                raise SessionFailedError("AGENT_FAILED", type(exc).__name__) from None
        return context

    def _product_map(self, a: AssignSession, context: SessionContext) -> ProductMap:
        """Fail closed on forbidden rules the worker cannot enforce: the session does not start (ADR 0047)."""
        try:
            return context.product_map()
        except InvalidRulesError as exc:
            for p in exc.problems:
                if self._events is not None:
                    self._events.record(
                        SessionEventType.guardrail_config_invalid,
                        EventActor.system,
                        {"rule_id": p.rule_id, "kind": p.kind, "problem": p.problem},
                    )
                log.error(
                    "guardrail.config_invalid",
                    session_id=str(a.session_id),
                    tenant_id=str(a.tenant_id),
                    rule_id=p.rule_id,
                    kind=p.kind,
                    problem=p.problem,
                )
            raise SessionFailedError("GUARDRAIL_CONFIG_INVALID", "forbidden rules invalid") from None

    async def _agent_setup(
        self,
        a: AssignSession,
        context: SessionContext,
        product_map: ProductMap,
        guard: Guardrails,
        runtime: SessionRuntime,
    ) -> AgentSetup:
        """The live agent's browser, events and usage; re-login reads the credential again (hard rule 4)."""
        assert self._events is not None
        meeting = a.channel is SessionChannel.meeting
        look = readability.for_channel(a.channel.value, context.app.zoom_percent)
        executor = ActionExecutor(
            cast(BrowserRuntime, runtime),
            guard,
            product_map,
            self._on_browser_event,
            cursor_scale=look.cursor_scale,
            highlight_font_px=look.highlight_font_px if meeting else None,
            after_change_ms=look.after_change_ms,
        )
        if meeting:  # 04-worker.md 12.6 readability; widget and link sessions keep the app's own zoom
            await readability.apply_zoom(runtime.page, look.zoom_percent)

        async def login_expired() -> bool:
            return await needs_login(runtime.page, product_map)

        async def relogin() -> None:
            credential = await self._d.secrets.get_login(a.credential_ref)
            try:
                await login(runtime.page, product_map, credential)
            finally:
                del credential
            log.info("login.relogin_ok", session_id=str(a.session_id))

        watch = BrowserWatch(runtime, product_map, relogin)
        await watch.save_login()
        return AgentSetup(
            assignment=a,
            context=context,
            product_map=product_map,
            browser=executor,
            record=self._events.record,
            usage=self._usage,
            login_expired=login_expired,
            relogin=relogin,
            browser_crashed=watch.crashed,
            recover_browser=watch.recover,
        )

    async def _live(self, a: AssignSession, context: SessionContext, start_ms: int = 0) -> EndReason:
        assert self._runner is not None and self._events is not None
        self._events.record(
            SessionEventType.session_started,
            EventActor.system,
            {
                "channel": a.channel.value,
                "language": context.session.language,
                "map_version_id": str(a.map_version_id),
                "prompt_version": prompts.prompt_version(),
            },
            latency_ms=start_ms,  # assignment to live: Core.Api's session_start_ms (ADR 0022)
        )
        runner = self._runner
        grace = asyncio.create_task(self._grace_on_stop(runner.signals))
        try:
            return await watch_session(runner.signals, a.limits.max_minutes, runner.idle, runner.say)
        finally:
            grace.cancel()

    async def _grace_on_stop(self, signals: SessionSignals) -> None:
        await self._stop.wait()
        log.warning("worker.sigterm_live", grace_s=self._d.timings.sigterm_grace_s)
        await asyncio.sleep(self._d.timings.sigterm_grace_s)
        signals.request_end(EndReason.worker_error)

    async def _ending(self, a: AssignSession, reason: EndReason, started: float) -> None:
        assert self._events is not None
        runner = self._runner
        if runner is not None:
            if reason is not EndReason.buyer_left:
                await _guarded("closing_line", runner.say(CLOSING_LINE), STEP_TIMEOUT_S)
            await _guarded("leave", runner.leave(), STEP_TIMEOUT_S)
        self._record_ended(reason, started)
        await _guarded("events_close", self._events.close(), None)
        recording = None
        if self._runtime is not None:
            video = self._runtime.video_path()
            await _guarded("browser_close", self._runtime.close(), STEP_TIMEOUT_S)
            recording = await _guarded("video", video, STEP_TIMEOUT_S)
            self._runtime = None
        refs = await _guarded(
            "upload",
            upload_artefacts(self._d.store, a.tenant_id, a.session_id, self._events.events, recording),
            None,
        )
        await self._complete(a, reason, started, refs or ArtefactRefs())

    async def _fail_bounded(self, a: AssignSession, code: str, started: float) -> None:
        try:
            await asyncio.wait_for(self._fail_session(a, code, started), self._d.timings.ending_s)
        except Exception as exc:
            log.error("session.fail_path_failed", reason=type(exc).__name__)
            if self.completed is None:
                await self._complete(a, EndReason.worker_error, started, ArtefactRefs())

    async def _fail_session(self, a: AssignSession, code: str, started: float) -> None:
        assert self._events is not None
        self._events.record(SessionEventType.error, EventActor.system, {"code": code, "stage": "assigned"})
        if self._runner is not None:
            await _guarded("leave", self._runner.leave(), STEP_TIMEOUT_S)
        if self._runtime is not None:
            await _guarded("browser_close", self._runtime.close(), STEP_TIMEOUT_S)
            self._runtime = None
        self._record_ended(EndReason.worker_error, started)
        await _guarded("events_close", self._events.close(), STEP_TIMEOUT_S)
        await self._complete(a, EndReason.worker_error, started, ArtefactRefs())

    def _record_ended(self, reason: EndReason, started: float) -> None:
        """`session.ended` with what Core.Api turns into session, cost and token metrics (ADR 0022)."""
        assert self._events is not None
        breakdown = self._usage.breakdown(self._d.prices)
        self._events.record(
            SessionEventType.session_ended,
            EventActor.system,
            {
                "end_reason": reason.value,
                "duration_s": round(max(0.0, time.monotonic() - started), 3),
                "cost_usd": breakdown.components,
                "cost_complete": breakdown.complete,
                "llm_tokens": {
                    model: {"input": inp, "output": out}
                    for model, (inp, out) in self._usage.token_totals().items()
                },
            },
        )

    async def _complete(
        self, a: AssignSession, reason: EndReason, started: float, refs: ArtefactRefs
    ) -> None:
        cost, complete = self._usage.cost_usd(self._d.prices)
        if not complete:
            log.warning("session.cost_incomplete", session_id=str(a.session_id))
        message = SessionCompleted(
            message_id=uuid7(),
            correlation_id=a.session_id,
            sent_at=datetime.now(UTC),
            schema_version=1,
            session_id=a.session_id,
            tenant_id=a.tenant_id,
            ended_at=datetime.now(UTC),
            end_reason=reason,
            transcript_ref=refs.transcript_ref,
            recording_ref=refs.recording_ref,
            action_log_ref=refs.action_log_ref,
            usage=self._usage.usage(time.monotonic() - started),
            cost_usd=cost,
        )
        for attempt in range(3):
            try:
                await asyncio.wait_for(self._d.bus.publish_completed(message), STEP_TIMEOUT_S)
                self.completed = message
                log.info("session.completed", session_id=str(a.session_id), end_reason=reason.value)
                return
            except Exception as exc:
                log.warning("session.complete_publish_failed", attempt=attempt + 1, reason=type(exc).__name__)
                await asyncio.sleep(0.5 * (attempt + 1))
        log.error("session.complete_lost", session_id=str(a.session_id))

    # ----- heartbeat, events, shutdown -----

    def _on_browser_event(self, event_type: str, payload: dict[str, Any]) -> None:
        if self._events is None:
            return
        try:
            kind = SessionEventType(event_type)
        except ValueError:
            return
        self._events.record(kind, EventActor.system, payload)

    async def _send_heartbeat(self) -> None:
        try:
            cpu, mem = self._stats.sample()
            message = WorkerHeartbeat(
                message_id=uuid7(),
                sent_at=datetime.now(UTC),
                schema_version=1,
                worker_id=self._d.registry.worker_id,
                region=self._d.registry.region,
                state=self._heartbeat_state,
                session_id=self._session_id,
                cpu_pct=cpu,
                mem_mb=mem,
                chromium_version=self._d.host.version or "unknown",
                build_sha=self._d.build_sha,
            )
            if self._heartbeat_state is WorkerState.ready:
                await self._d.registry.refresh_ready()
            elif self._heartbeat_state is WorkerState.busy and self._session_id is not None:
                await self._d.registry.mark_busy(str(self._session_id))
            await asyncio.wait_for(self._d.bus.publish_heartbeat(message), STEP_TIMEOUT_S)
        except Exception as exc:  # a missed heartbeat is retried on the next tick
            log.warning("worker.heartbeat_failed", reason=type(exc).__name__)

    async def _heartbeat_loop(self) -> None:
        while True:
            await asyncio.sleep(self._d.timings.heartbeat_s)
            if self._heartbeat_state is not WorkerState.warming:
                await self._send_heartbeat()

    async def _shutdown(self) -> None:
        if self._heartbeat_task is not None:
            self._heartbeat_task.cancel()
            with contextlib.suppress(asyncio.CancelledError):
                await self._heartbeat_task
        if self._runtime is not None:
            with contextlib.suppress(Exception):
                await self._runtime.close()
        for step in (self._d.registry.remove, self._d.bus.close, self._d.host.close, *self._d.closers):
            try:
                await step()
            except Exception as exc:
                log.warning(
                    "worker.shutdown_step_failed",
                    step=getattr(step, "__name__", "?"),
                    reason=type(exc).__name__,
                )
        log.info("worker.exit", code=self.state.exit_code, phases=[p.value for p in self.state.history])
        sys.stdout.flush()
