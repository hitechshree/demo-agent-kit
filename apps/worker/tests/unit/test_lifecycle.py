"""Worker lifecycle (04-worker.md section 1) end to end with fakes: phases, budgets, failures, signals."""

from __future__ import annotations

import asyncio
import json
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from typing import Any
from uuid import uuid4

import fakeredis
import httpx
import pytest
import respx

from demo_agent.browser.login import LoginFailedError
from demo_agent.contracts.models import (
    AssignSession,
    EndReason,
    RunTestJob,
    SessionEventType,
    WorkerState,
)
from demo_agent.contracts.models import TestJobKind as JobKind
from demo_agent.explore.test_jobs import TestJobOutcome
from demo_agent.knowledge.map_client import ProductMap
from demo_agent.providers.object_store import FakeObjectStore
from demo_agent.providers.secrets import FakeSecretStore, LoginCredential
from demo_agent.session import lifecycle as lifecycle_module
from demo_agent.session.bus import FakeBus
from demo_agent.session.context import SessionContext
from demo_agent.session.costs import PriceTable, TokenPrice
from demo_agent.session.lifecycle import ProcessStats, Worker, WorkerDeps
from demo_agent.session.live import CLOSING_LINE, SessionSignals
from demo_agent.session.recovery import IdleTracker
from demo_agent.session.registry import WorkerRegistry
from demo_agent.session.state import Phase, Timings
from demo_agent.session.storage_state import StateCipher, StorageStateCache
from tests.unit.conftest import TENANT_ID, assignment_dict, context_dict

CORE = "http://core-api:8080"
FAST = Timings(
    connect_s=0.5,
    warm_s=0.5,
    assign_s=0.5,
    ending_s=1.0,
    heartbeat_s=0.02,
    sigterm_grace_s=0.05,
    event_flush_s=0.02,
)


class FakeHost:
    def __init__(self, fail: bool = False, delay: float = 0.0) -> None:
        self.started = False
        self.closed = False
        self._fail = fail
        self._delay = delay

    @property
    def version(self) -> str:
        return "131.0" if self.started else ""

    async def start(self, headless: bool = True) -> None:
        await asyncio.sleep(self._delay)
        if self._fail:
            raise RuntimeError("chromium failed")
        self.started = True

    async def close(self) -> None:
        self.closed = True


@dataclass
class FakeRuntime:
    on_event: Any
    video: Path | None = None
    started_with: dict[str, Any] = field(default_factory=dict)
    closed: bool = False
    page: Any = "page"

    async def start(
        self,
        headless: bool = True,
        display: str | None = None,
        *,
        host: Any = None,
        storage_state: dict[str, Any] | None = None,
        record_dir: Path | None = None,
    ) -> Any:
        self.started_with = {"host": host, "record_dir": record_dir}
        self.on_event("guardrail.blocked", {"rule_id": "r1", "password": "x"})
        self.on_event("not.an.event", {})
        return self.page

    async def restart_context(self, storage_state: dict[str, Any] | None = None) -> Any:
        return self.page

    async def storage_state(self) -> dict[str, Any]:
        return {"cookies": []}

    async def start_recording(self, record_dir: Path) -> Any:
        self.started_with["recording"] = record_dir
        return self.page

    def video_path(self) -> Any:
        return asyncio.sleep(0, result=self.video)

    async def close(self) -> None:
        self.closed = True


class FakeRunner:
    def __init__(self, on_join: str = "leave") -> None:
        self.signals = SessionSignals()
        self.idle = IdleTracker()
        self.said: list[str] = []
        self.joined: Any = None
        self.left = False
        self._on_join = on_join

    async def join(self, page: Any) -> None:
        self.joined = page
        if self._on_join == "leave":
            asyncio.get_running_loop().call_later(0.05, self.signals.left)
        elif self._on_join == "done":
            asyncio.get_running_loop().call_later(0.05, self.signals.request_end, EndReason.buyer_done)
        elif self._on_join == "fail":
            raise RuntimeError("livekit down")

    async def say(self, text: str) -> None:
        self.said.append(text)

    async def leave(self) -> None:
        self.left = True


@dataclass
class Harness:
    bus: FakeBus
    redis: fakeredis.FakeAsyncRedis
    host: FakeHost
    runner: FakeRunner
    store: FakeObjectStore
    runtimes: list[FakeRuntime]
    worker: Worker
    http: httpx.AsyncClient
    sign_ins: list[bool]


def make(
    tmp_path: Path,
    monkeypatch: pytest.MonkeyPatch,
    *,
    runner: FakeRunner | None = None,
    host: FakeHost | None = None,
    connect_error: bool = False,
    login: str = "ok",
    secrets: dict[str, LoginCredential] | None = None,
    timings: Timings = FAST,
    video: bool = True,
) -> Harness:
    bus = FakeBus()
    redis = fakeredis.FakeAsyncRedis()
    host = host or FakeHost()
    runner = runner or FakeRunner()
    store = FakeObjectStore()
    runtimes: list[FakeRuntime] = []
    sign_ins: list[bool] = []
    recording = tmp_path / "rec.webm"
    recording.write_bytes(b"webm")

    async def fake_sign_in(
        browser: Any,
        product_map: ProductMap,
        credential: LoginCredential,
        cache: Any,
        app_id: Any,
        version: str,
    ) -> bool:
        assert credential.password == "pw"
        sign_ins.append(True)
        if login == "fail":
            raise LoginFailedError("no")
        if login == "slow":
            await asyncio.sleep(5)
        return False

    monkeypatch.setattr(lifecycle_module, "sign_in", fake_sign_in)

    def runtime_factory(product_map: ProductMap, guard: Any, on_event: Any) -> FakeRuntime:
        runtime = FakeRuntime(on_event, video=recording if video else None)
        runtimes.append(runtime)
        return runtime

    async def connect() -> None:
        if connect_error:
            raise ConnectionError("broker down")

    http = httpx.AsyncClient()
    cipher = StateCipher("k" * 40)
    deps = WorkerDeps(
        bus=bus,
        registry=WorkerRegistry(redis, "w-test", "in"),
        host=host,
        runtime_factory=runtime_factory,
        runner_factory=lambda a, c: runner,
        secrets=FakeSecretStore(
            secrets if secrets is not None else {"dev/fixture/login": LoginCredential("u", "pw")}
        ),
        http=http,
        store=store,
        core_api_url=CORE,
        connect=connect,
        cache=StorageStateCache(redis, cipher),
        cipher=cipher,
        prices=PriceTable(version=1, llm={"ollama/qwen3:4b": TokenPrice(0.0, 0.0)}),
        warmups=(lambda: asyncio.sleep(0), _failing_warmup),
        timings=timings,
        record_dir=tmp_path,
    )
    return Harness(bus, redis, host, runner, store, runtimes, Worker(deps), http, sign_ins)


async def _failing_warmup() -> None:
    raise ConnectionError("tts warm-up failed")


async def deliver_when_ready(h: Harness, assignment: AssignSession | RunTestJob) -> None:
    for _ in range(200):
        if h.bus.listening:
            h.bus.deliver(assignment)
            return
        await asyncio.sleep(0.01)
    raise AssertionError("worker never became ready")


def mock_context(**app: Any) -> respx.Route:
    return respx.get(f"{CORE}/internal/v1/worker/session").mock(
        return_value=httpx.Response(200, json=context_dict(**app))
    )


async def run_with(h: Harness, assignment: AssignSession | RunTestJob | None) -> int:
    feeder = asyncio.create_task(deliver_when_ready(h, assignment)) if assignment else None
    code = await asyncio.wait_for(h.worker.run(), 10)
    if feeder is not None:
        await feeder
    await h.http.aclose()
    return code


def all_events(h: Harness) -> list[Any]:
    return [e for batch in h.bus.batches for e in batch.events]


@respx.mock
async def test_happy_path_serves_one_session_and_exits_0(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    route = mock_context()
    h = make(tmp_path, monkeypatch)
    assert await run_with(h, assignment) == 0
    assert h.worker.state.history == (
        Phase.STARTING,
        Phase.WARMING,
        Phase.READY,
        Phase.ASSIGNED,
        Phase.LIVE,
        Phase.ENDING,
        Phase.EXITED,
    )
    assert route.calls[0].request.headers["Authorization"] == "Bearer worker-jwt"
    states = [hb.state for hb in h.bus.heartbeats]
    assert WorkerState.ready in states and WorkerState.busy in states
    assert all(
        hb.session_id == assignment.session_id for hb in h.bus.heartbeats if hb.state is WorkerState.busy
    )
    completed = h.bus.completed[0]
    assert completed.end_reason is EndReason.buyer_left and completed.tenant_id == TENANT_ID
    assert completed.recording_ref and completed.recording_ref.startswith(f"tenants/{TENANT_ID}/")
    assert completed.transcript_ref and completed.action_log_ref and completed.cost_usd == 0.0
    types = [e.type for e in all_events(h)]
    assert types[0] is SessionEventType.guardrail_blocked
    assert SessionEventType.session_started in types and types[-1] is SessionEventType.session_ended
    started = next(e for e in all_events(h) if e.type is SessionEventType.session_started)
    assert started.latency_ms is not None and started.latency_ms >= 0  # Core.Api: session_start_ms
    ended = all_events(h)[-1].payload
    assert ended["end_reason"] == "buyer_left" and ended["duration_s"] >= 0
    assert ended["cost_usd"] == {"llm": 0.0, "stt": 0.0, "tts": 0.0, "meeting": 0.0}
    assert ended["cost_complete"] is True and ended["llm_tokens"] == {}
    blocked = next(e for e in all_events(h) if e.type is SessionEventType.guardrail_blocked)
    assert blocked.payload["password"] == "[redacted]"
    assert h.runner.joined == "page" and h.runner.left and h.runner.said == []  # buyer left: no closing line
    assert h.runtimes[0].closed and h.runtimes[0].started_with["recording"] == tmp_path
    assert h.host.closed and h.bus.closed
    assert await h.redis.get("worker:w-test") is None
    assert await h.redis.smembers("workers:ready:in") == set()


@respx.mock
async def test_closing_line_when_the_buyer_is_still_there(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch, runner=FakeRunner("done"))
    assert await run_with(h, assignment) == 0
    assert h.runner.said == [CLOSING_LINE]
    assert h.bus.completed[0].end_reason is EndReason.buyer_done


async def test_sigterm_while_ready_leaves_the_pool_and_exits_0(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    h = make(tmp_path, monkeypatch)

    async def stop_when_ready() -> None:
        while not h.bus.listening:  # noqa: ASYNC110 - polling a fake
            await asyncio.sleep(0.01)
        assert await h.redis.smembers("workers:ready:in") == {b"w-test"}
        h.worker.request_stop()

    stopper = asyncio.create_task(stop_when_ready())
    assert await run_with(h, None) == 0
    await stopper
    assert h.worker.state.phase is Phase.EXITED and not h.bus.completed
    assert await h.redis.smembers("workers:ready:in") == set()


@respx.mock
async def test_sigterm_while_live_ends_with_worker_error_after_the_grace(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch, runner=FakeRunner("stay"))

    async def stop_when_live() -> None:
        while h.worker.state.phase is not Phase.LIVE:  # noqa: ASYNC110 - polling a fake
            await asyncio.sleep(0.01)
        h.worker.request_stop()

    stopper = asyncio.create_task(stop_when_live())
    assert await run_with(h, assignment) == 0
    await stopper
    assert h.bus.completed[0].end_reason is EndReason.worker_error


async def test_connect_failure_exits_1(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    h = make(tmp_path, monkeypatch, connect_error=True)
    assert await run_with(h, None) == 1
    assert h.worker.state.history == (Phase.STARTING, Phase.FAILED)


async def test_warm_failure_and_timeout_exit_1(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    assert await run_with(make(tmp_path, monkeypatch, host=FakeHost(fail=True)), None) == 1
    slow = make(tmp_path, monkeypatch, host=FakeHost(delay=2))
    assert await run_with(slow, None) == 1
    assert slow.worker.state.history[-1] is Phase.FAILED


async def _expect_failed_session(h: Harness, assignment: AssignSession, code: str) -> None:
    assert await run_with(h, assignment) == 1
    assert h.worker.state.history[-2:] == (Phase.ASSIGNED, Phase.FAILED)
    assert h.bus.completed[0].end_reason is EndReason.worker_error
    errors = [e for e in all_events(h) if e.type is SessionEventType.error]
    assert errors and errors[0].payload == {"code": code, "stage": "assigned"}
    ended = [e for e in all_events(h) if e.type is SessionEventType.session_ended]
    assert len(ended) == 1 and ended[0].payload["end_reason"] == "worker_error"


async def test_assignment_without_worker_token_fails(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    bad = AssignSession.model_validate(assignment_dict(worker_token=None))
    await _expect_failed_session(make(tmp_path, monkeypatch), bad, "INVALID_ASSIGNMENT")


@respx.mock
async def test_context_for_another_app_fails(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context(id="0193c6a1-0000-7000-8000-0000000000ff")
    await _expect_failed_session(make(tmp_path, monkeypatch), assignment, "INVALID_ASSIGNMENT")


@respx.mock
async def test_context_unavailable_fails(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    respx.get(f"{CORE}/internal/v1/worker/session").mock(return_value=httpx.Response(409))
    await _expect_failed_session(make(tmp_path, monkeypatch), assignment, "CONTEXT_FAILED")


@respx.mock
async def test_missing_credential_fails(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    await _expect_failed_session(make(tmp_path, monkeypatch, secrets={}), assignment, "CREDENTIAL_MISSING")


@respx.mock
async def test_unparseable_forbidden_rule_fails_closed_before_any_browser_work(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    """ADR 0047: the session never starts with a forbidden rule the worker cannot enforce."""
    data = context_dict()
    rule_id = "0193c6a1-0000-7000-8000-0000000000aa"
    data["map"]["forbidden_rules"].append({"id": rule_id, "kind": "element", "pattern": {"name": "Delete"}})
    respx.get(f"{CORE}/internal/v1/worker/session").mock(return_value=httpx.Response(200, json=data))
    h = make(tmp_path, monkeypatch)
    await _expect_failed_session(h, assignment, "GUARDRAIL_CONFIG_INVALID")
    invalid = [e for e in all_events(h) if e.type is SessionEventType.guardrail_config_invalid]
    assert [e.payload for e in invalid] == [
        {"rule_id": rule_id, "kind": "element", "problem": "pattern does not fit its kind"}
    ]
    assert h.runtimes == [] and h.sign_ins == []


@respx.mock
async def test_reset_failure_fails(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context(reset_method="http_hook", reset_hook_url="http://fixture:4000/__reset")
    respx.post("http://fixture:4000/__reset").mock(return_value=httpx.Response(500))
    await _expect_failed_session(make(tmp_path, monkeypatch), assignment, "RESET_FAILED")


@respx.mock
async def test_login_failure_fails_and_closes_the_browser(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch, login="fail")
    await _expect_failed_session(h, assignment, "LOGIN_FAILED")
    assert h.runtimes[0].closed


@respx.mock
async def test_slow_start_exceeds_the_assign_budget(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    await _expect_failed_session(make(tmp_path, monkeypatch, login="slow"), assignment, "ASSIGN_TIMEOUT")


@respx.mock
async def test_media_join_failure_is_reported(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch, runner=FakeRunner("fail"))
    await _expect_failed_session(h, assignment, "MEDIA_FAILED")
    assert h.runner.left and h.runtimes[0].closed


@respx.mock
async def test_unexpected_start_error_fails_the_session(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch)

    def broken_factory(product_map: ProductMap, guard: Any, on_event: Any) -> Any:
        raise KeyError("bug")

    h.worker._d.runtime_factory = broken_factory
    await _expect_failed_session(h, assignment, "START_FAILED")


@respx.mock
async def test_crash_while_live_still_ends_the_session(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch)

    async def broken_watch(*args: Any, **kwargs: Any) -> EndReason:
        raise ValueError("bug in live")

    monkeypatch.setattr(lifecycle_module, "watch_session", broken_watch)
    assert await run_with(h, assignment) == 0
    assert h.bus.completed[0].end_reason is EndReason.worker_error and h.host.closed


@respx.mock
async def test_recording_disabled_by_the_tenant(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    data = context_dict()
    data["tenant"]["recording_enabled"] = False
    respx.get(f"{CORE}/internal/v1/worker/session").mock(return_value=httpx.Response(200, json=data))
    h = make(tmp_path, monkeypatch, video=False)
    assert await run_with(h, assignment) == 0
    assert h.runtimes[0].started_with["record_dir"] is None
    assert h.bus.completed[0].recording_ref is None


@respx.mock
async def test_ending_timeout_still_reports_completion(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    runner = FakeRunner()

    async def slow_leave() -> None:
        await asyncio.sleep(5)

    runner.leave = slow_leave  # type: ignore[method-assign]
    h = make(tmp_path, monkeypatch, runner=runner, timings=Timings(**{**FAST.__dict__, "ending_s": 0.1}))
    assert await run_with(h, assignment) == 0
    completed = h.bus.completed[0]
    assert completed.end_reason is EndReason.buyer_left and completed.transcript_ref is None


@respx.mock
async def test_completion_that_cannot_be_published_is_logged_not_raised(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    monkeypatch.setattr("demo_agent.session.lifecycle.asyncio.sleep", _instant_sleep)
    h = make(tmp_path, monkeypatch)

    async def broken(message: Any) -> None:
        raise ConnectionError("down")

    h.bus.publish_completed = broken  # type: ignore[method-assign]
    assert await run_with(h, assignment) == 0
    assert h.worker.completed is None


_real_sleep = asyncio.sleep


async def _instant_sleep(delay: float, result: Any = None) -> Any:
    return await _real_sleep(min(delay, 0.01), result)


def test_context_model_accepts_the_core_api_shape() -> None:
    assert SessionContext.model_validate(context_dict()).app.home_marker == "Dashboard"


def test_process_stats_are_non_negative() -> None:
    cpu, mem = ProcessStats().sample()
    assert cpu >= 0 and mem >= 0


# ----- review fixes: pool ordering, the stop race, guarded ending -----


async def test_the_assignment_queue_exists_before_the_worker_is_offered(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    h = make(tmp_path, monkeypatch)
    order: list[str] = []
    listen = h.bus.listen_for_assignment
    mark = h.worker._d.registry.mark_ready

    async def listening(worker_id: str) -> asyncio.Queue[AssignSession | RunTestJob]:
        order.append("listen")
        return await listen(worker_id)

    async def ready() -> None:
        order.append("ready")
        await mark()
        h.worker.request_stop()

    monkeypatch.setattr(h.bus, "listen_for_assignment", listening)
    monkeypatch.setattr(h.worker._d.registry, "mark_ready", ready)
    assert await run_with(h, None) == 0
    assert order == ["listen", "ready"]


@respx.mock
async def test_an_assignment_that_races_sigterm_is_closed_not_dropped(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    h = make(tmp_path, monkeypatch)
    real_stop = h.bus.stop_listening

    async def stop_after_delivery() -> None:
        # The broker delivered (and acked) the assignment while SIGTERM was being handled.
        h.bus.deliver(assignment)
        await real_stop()

    async def stop_when_ready() -> None:
        while not h.bus.listening:  # noqa: ASYNC110 - polling a fake
            await asyncio.sleep(0.01)
        monkeypatch.setattr(h.bus, "stop_listening", stop_after_delivery)
        h.worker.request_stop()

    stopper = asyncio.create_task(stop_when_ready())
    assert await run_with(h, None) == 1
    await stopper
    assert h.bus.completed and h.bus.completed[0].end_reason is EndReason.worker_error
    assert any(e.payload.get("code") == "WORKER_STOPPING" for e in all_events(h))


@respx.mock
async def test_session_completed_is_sent_even_when_ending_steps_fail(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch)

    async def broken_leave() -> None:
        raise RuntimeError("livekit gone")

    async def broken_upload(*args: Any, **kwargs: Any) -> Any:
        raise ValueError("odd payload")

    monkeypatch.setattr(h.runner, "leave", broken_leave)
    monkeypatch.setattr(lifecycle_module, "upload_artefacts", broken_upload)
    assert await run_with(h, assignment) == 0
    assert len(h.bus.completed) == 1
    assert h.bus.completed[0].transcript_ref is None


@respx.mock
async def test_a_hanging_completion_publish_is_bounded(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch)

    async def hang(message: Any) -> None:
        await asyncio.Event().wait()

    monkeypatch.setattr(lifecycle_module, "STEP_TIMEOUT_S", 0.05)
    monkeypatch.setattr(h.bus, "publish_completed", hang)
    monkeypatch.setattr("demo_agent.session.lifecycle.asyncio.sleep", _instant_sleep)
    assert await run_with(h, assignment) == 0
    assert h.worker.completed is None


class AgentRunner(FakeRunner):
    """A runner that hosts the live agent (task 1.7)."""

    def __init__(self, fail: bool = False) -> None:
        super().__init__("leave")
        self.setup: Any = None
        self._fail = fail

    async def start_agent(self, setup: Any) -> None:
        if self._fail:
            raise RuntimeError("no llm")
        self.setup = setup


@respx.mock
async def test_agent_host_gets_the_setup_and_relogin_reads_the_credential_again(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    runner = AgentRunner()
    h = make(tmp_path, monkeypatch, runner=runner)
    assert await run_with(h, assignment) == 0
    setup = runner.setup
    assert setup is not None and setup.assignment.session_id == assignment.session_id
    assert setup.context.persona.name == "Eva"
    logins: list[str] = []

    async def fake_login(page: Any, product_map: ProductMap, credential: LoginCredential) -> None:
        logins.append(credential.username)

    async def fake_needs_login(page: Any, product_map: ProductMap) -> bool:
        return bool(page == "page")

    monkeypatch.setattr(lifecycle_module, "login", fake_login)
    monkeypatch.setattr(lifecycle_module, "needs_login", fake_needs_login)
    assert await setup.login_expired() is True
    await setup.relogin()
    assert logins == ["u"]


@respx.mock
async def test_agent_start_failure_fails_the_session(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, assignment: AssignSession
) -> None:
    mock_context()
    h = make(tmp_path, monkeypatch, runner=AgentRunner(fail=True))
    await _expect_failed_session(h, assignment, "AGENT_FAILED")


# ----- test jobs (ADR 0041): RunTestJob on the worker queue instead of AssignSession -----


def make_test_job(spec: dict[str, Any] | None = None) -> RunTestJob:
    return RunTestJob(
        message_id=uuid4(),
        sent_at=datetime.now(UTC),
        schema_version=1,
        job_id=uuid4(),
        tenant_id=TENANT_ID,
        app_id=uuid4(),
        kind=JobKind.test_login,
        worker_token="job-jwt",
        spec=spec if spec is not None else {},
    )


async def test_a_test_job_runs_instead_of_a_session_and_the_worker_exits_0(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    h = make(tmp_path, monkeypatch)
    handled: list[RunTestJob] = []

    async def handler(job: RunTestJob) -> TestJobOutcome:
        handled.append(job)
        return TestJobOutcome(ok=True, message="ok")

    h.worker._d.test_job_handler = handler
    job = make_test_job()
    assert await run_with(h, job) == 0
    assert handled == [job]
    assert h.worker.state.history[-4:] == (Phase.ASSIGNED, Phase.LIVE, Phase.ENDING, Phase.EXITED)
    assert not h.bus.completed and not h.bus.batches and not h.runtimes
    assert WorkerState.busy in [hb.state for hb in h.bus.heartbeats]
    assert h.host.closed and h.bus.closed
    assert await h.redis.smembers("workers:ready:in") == set()


async def test_a_crashing_or_slow_test_job_still_exits_0(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr(lifecycle_module, "TEST_JOB_TIMEOUT_S", 0.05)

    async def slow(job: RunTestJob) -> TestJobOutcome:
        await asyncio.sleep(5)
        return TestJobOutcome(ok=True, message="late")

    async def crash(job: RunTestJob) -> TestJobOutcome:
        raise RuntimeError("bug")

    for handler in (slow, crash):
        h = make(tmp_path, monkeypatch)
        h.worker._d.test_job_handler = handler
        assert await run_with(h, make_test_job()) == 0
        assert h.worker.state.phase is Phase.EXITED


@respx.mock
async def test_the_default_handler_reports_the_outcome_to_core_api(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    route = respx.post(f"{CORE}/internal/v1/worker/jobs/result").mock(return_value=httpx.Response(204))
    h = make(tmp_path, monkeypatch)
    assert await run_with(h, make_test_job({"app": {"name": "no base url"}})) == 0
    assert route.calls[0].request.headers["Authorization"] == "Bearer job-jwt"
    assert json.loads(route.calls[0].request.content) == {
        "ok": False,
        "message": "The job spec is not valid.",
        "failed_step": None,
        "steps_done": None,
    }


@respx.mock
async def test_a_test_job_that_races_sigterm_is_reported_failed(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
) -> None:
    route = respx.post(f"{CORE}/internal/v1/worker/jobs/result").mock(return_value=httpx.Response(204))
    h = make(tmp_path, monkeypatch)
    real_stop = h.bus.stop_listening

    async def stop_after_delivery() -> None:
        h.bus.deliver(make_test_job())
        await real_stop()

    async def stop_when_ready() -> None:
        while not h.bus.listening:  # noqa: ASYNC110 - polling a fake
            await asyncio.sleep(0.01)
        monkeypatch.setattr(h.bus, "stop_listening", stop_after_delivery)
        h.worker.request_stop()

    stopper = asyncio.create_task(stop_when_ready())
    assert await run_with(h, None) == 1
    await stopper
    assert json.loads(route.calls[0].request.content)["message"] == "The worker was stopping; try again."
    assert not h.bus.completed
