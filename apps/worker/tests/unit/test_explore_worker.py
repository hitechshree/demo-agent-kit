"""Explore worker (ADR 0043): pool, AssignExplore, job API, progress reports, screenshots, draft map."""

from __future__ import annotations

import asyncio
import json
import uuid
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

import fakeredis
import httpx
import pytest

from demo_agent import contracts as c
from demo_agent.explore import reporter as reporter_mod
from demo_agent.explore.diff import DiffReport
from demo_agent.explore.models import DraftPage, ExploreProgress, ImportDocument
from demo_agent.explore.replay import ReplayReport, ReplayResult
from demo_agent.explore.reporter import JobApi, JobApiError, ProgressReporter, make_update
from demo_agent.explore.run import ExploreJob, ExploreOutcome, ExploreStats
from demo_agent.explore.screens import LocalScreens, ObjectStoreScreens, screen_key
from demo_agent.explore.worker import ExploreWorker, ExploreWorkerDeps
from demo_agent.providers.object_store import FakeObjectStore
from demo_agent.providers.secrets import FakeSecretStore, LoginCredential
from demo_agent.session.bus import parse_explore_assignment
from demo_agent.session.registry import EXPLORE_POOL, WorkerRegistry

TENANT = uuid.UUID("0193f2a0-0000-7000-8000-000000000001")
APP = uuid.UUID("0193f2a0-0000-7000-8000-000000000002")
JOB = uuid.UUID("0193f2a0-0000-7000-8000-000000000102")
MAP = uuid.UUID("0193f2a0-0000-7000-8000-000000000555")
CORE = "http://core.test"
TOKEN = "job-token-not-logged"


def assignment(**changes: Any) -> c.AssignExplore:
    value: dict[str, Any] = {
        "message_id": "0193f2a0-0000-7000-8000-000000000101",
        "sent_at": "2026-12-16T10:00:00Z",
        "schema_version": 1,
        "job_id": str(JOB),
        "tenant_id": str(TENANT),
        "app_id": str(APP),
        "kind": "explore",
        "worker_token": TOKEN,
    }
    return c.AssignExplore.model_validate(value | changes)


def job_spec(**changes: Any) -> dict[str, Any]:
    return {
        "job_id": str(JOB),
        "tenant_id": str(TENANT),
        "app_id": str(APP),
        "kind": "explore",
        "app": {"name": "Fixture", "base_url": "http://app.test", "url_allowlist": ["http://app.test/**"]},
        "credential_ref": "tenant/x/app/y/login",
        "forbidden_rules": [],
        "published_map": None,
        "max_pages": 300,
        "max_minutes": 120,
    } | changes


def draft() -> ImportDocument:
    return ImportDocument(pages=(DraftPage(page_key="home", url_pattern="/", title="Home"),))


def stats() -> ExploreStats:
    return ExploreStats(
        pages_visited=3,
        patterns_found=2,
        elapsed_s=1.0,
        pages_per_hour=10800.0,
        guardrail_blocked=0,
        refused_actions=0,
        failed_actions=0,
        stopped_reason="queue_empty",
        summaries_source={"heuristic": 2},
        grouping_source="heuristic",
    )


@dataclass
class CoreApi:
    """Core.Api's explore-job routes as an httpx mock transport."""

    spec: dict[str, Any] = field(default_factory=job_spec)
    spec_status: int = 200
    update_status: int = 204
    draft_status: int = 201
    updates: list[dict[str, Any]] = field(default_factory=list)
    drafts: list[dict[str, Any]] = field(default_factory=list)
    tokens: set[str] = field(default_factory=set)

    def handle(self, request: httpx.Request) -> httpx.Response:
        self.tokens.add(request.headers.get("Authorization", ""))
        path = request.url.path
        if path == reporter_mod.JOB_PATH:
            return httpx.Response(self.spec_status, json=self.spec)
        if path == reporter_mod.UPDATES_PATH:
            self.updates.append(json.loads(request.content))
            return httpx.Response(self.update_status)
        if path == reporter_mod.DRAFT_PATH:
            self.drafts.append(json.loads(request.content))
            return httpx.Response(self.draft_status, json={"map_id": str(MAP), "version": 2})
        return httpx.Response(404)

    def client(self) -> httpx.AsyncClient:
        return httpx.AsyncClient(transport=httpx.MockTransport(self.handle))


@dataclass
class FakeExploreBus:
    inbox: asyncio.Queue[c.AssignExplore] = field(default_factory=asyncio.Queue)
    listening: str | None = None
    closed: bool = False
    fail: bool = False

    async def listen_for_explore(self, worker_id: str) -> asyncio.Queue[c.AssignExplore]:
        if self.fail:
            raise ConnectionError("broker down")
        self.listening = worker_id
        return self.inbox

    async def stop_listening(self) -> None:
        self.listening = None

    async def close(self) -> None:
        self.closed = True


@pytest.fixture(autouse=True)
def no_retry_delay(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(reporter_mod, "RETRY_DELAYS_S", (0.0, 0.0))


def make_worker(
    core: CoreApi,
    *,
    explore: Any = None,
    replay: Any = None,
    secrets: FakeSecretStore | None = None,
    bus: FakeExploreBus | None = None,
    store: FakeObjectStore | None = None,
    tmp: Path | None = None,
) -> tuple[ExploreWorker, FakeExploreBus, fakeredis.FakeAsyncRedis, FakeObjectStore]:
    redis = fakeredis.FakeAsyncRedis()
    bus = bus or FakeExploreBus()
    store = store or FakeObjectStore()
    secrets = secrets or FakeSecretStore({"tenant/x/app/y/login": LoginCredential("u", "p")})

    async def connect() -> None:
        return None

    deps = ExploreWorkerDeps(
        bus=bus,
        registry=WorkerRegistry(redis, "x-test", "in", pool=EXPLORE_POOL),
        http=core.client(),
        store=store,
        secrets=secrets,
        core_api_url=CORE,
        connect=connect,
        out_dir=tmp,
        heartbeat_s=0.01,
        report_interval_s=0.01,
    )
    if explore is not None:
        deps.explore = explore
    if replay is not None:
        deps.replay = replay
    return ExploreWorker(deps), bus, redis, store


def fake_explore(seen: dict[str, Any], *, fail: bool = False) -> Any:
    async def run(job: ExploreJob, out_dir: Path, **kwargs: Any) -> ExploreOutcome:
        seen["job"], seen["credential"] = job, kwargs["credential"]
        kwargs["progress_sink"](
            ExploreProgress(pages_visited=2, patterns_found=1, pages_queued=4, max_pages=300)
        )
        await asyncio.sleep(0.05)  # the reporter posts the snapshot meanwhile
        seen["screen"] = await kwargs["screens"].save("abc123.jpg", b"jpeg")
        if fail:
            raise TimeoutError("page text must not leak")
        return ExploreOutcome(
            draft=draft(),
            diff=DiffReport(playbooks_at_risk=("pb.a",)),
            stats=stats(),
            progress=ExploreProgress(status="succeeded", pages_visited=3, patterns_found=2, max_pages=300),
        )

    return run


# ---------------------------------------------------------------- lifecycle


async def test_explore_worker_runs_one_job_and_reports_progress_screens_and_draft(tmp_path: Path) -> None:
    core = CoreApi()
    seen: dict[str, Any] = {}
    worker, bus, redis, store = make_worker(core, explore=fake_explore(seen), tmp=tmp_path)
    bus.inbox.put_nowait(assignment())

    assert await worker.run() == 0

    assert seen["job"].job_id == str(JOB) and seen["credential"].username == "u"
    statuses = [u["status"] for u in core.updates]
    assert statuses[0] == "running" and statuses[-1] == "succeeded"
    assert any(u.get("progress", {}).get("pages_visited") == 2 for u in core.updates[1:-1])
    final = core.updates[-1]
    assert final["draft_map_id"] == str(MAP)
    assert final["result"]["diff"]["playbooks_at_risk"] == ["pb.a"]
    assert final["result"]["screenshots"] == {"uploaded": 1, "failed": 0}
    key = screen_key(TENANT, JOB, "abc123.jpg")
    assert seen["screen"] == key and store.objects[key] == (b"jpeg", "image/jpeg")
    assert core.drafts[0]["format_version"] == 1
    assert core.tokens == {f"Bearer {TOKEN}"}
    assert bus.closed and bus.listening is None
    assert not await redis.exists("worker:x-test") and not await redis.smembers("workers:explore:in")


async def test_explore_worker_replays_playbooks(tmp_path: Path) -> None:
    core = CoreApi(spec=job_spec(kind="playbook_replay"))

    async def replay(job: ExploreJob, **kwargs: Any) -> ReplayReport:
        return ReplayReport(results=(ReplayResult(key="pb.ok", ok=True), ReplayResult(key="pb.x", ok=False)))

    worker, bus, _, _ = make_worker(core, replay=replay, tmp=tmp_path)
    bus.inbox.put_nowait(assignment(kind="playbook_replay"))
    assert await worker.run() == 0
    assert core.updates[-1]["status"] == "succeeded"
    assert core.updates[-1]["result"]["broken"] == ["pb.x"]
    assert core.drafts == []


@pytest.mark.parametrize(
    ("core", "assign", "secrets", "code"),
    [
        (CoreApi(spec_status=409), {}, None, "CONTEXT_FAILED"),
        (CoreApi(spec=job_spec(job_id=str(uuid.uuid4()))), {}, None, "CONTEXT_FAILED"),
        (CoreApi(spec=job_spec(tenant_id=str(uuid.uuid4()))), {}, None, "INVALID_ASSIGNMENT"),
        (CoreApi(), {}, FakeSecretStore(), "CREDENTIAL_MISSING"),
        (CoreApi(draft_status=400), {}, None, "DRAFT_REJECTED"),
    ],
)
async def test_explore_worker_reports_a_failed_job_with_a_code(
    tmp_path: Path, core: CoreApi, assign: dict[str, Any], secrets: FakeSecretStore | None, code: str
) -> None:
    worker, bus, _, _ = make_worker(core, explore=fake_explore({}), secrets=secrets, tmp=tmp_path)
    bus.inbox.put_nowait(assignment(**assign))
    assert await worker.run() == 1
    final = core.updates[-1]
    assert final["status"] == "failed" and final["error"].startswith(code)


async def test_explore_failure_reports_the_exception_type_only(tmp_path: Path) -> None:
    core = CoreApi()
    worker, bus, _, _ = make_worker(core, explore=fake_explore({}, fail=True), tmp=tmp_path)
    bus.inbox.put_nowait(assignment())
    assert await worker.run() == 1
    assert core.updates[-1]["error"] == "EXPLORE_FAILED: TimeoutError"
    assert "page text" not in json.dumps(core.updates)


async def test_explore_worker_keeps_the_pool_heartbeat_and_leaves_on_stop() -> None:
    worker, bus, redis, _ = make_worker(CoreApi())
    task = asyncio.create_task(worker.run())
    for _ in range(200):
        if await redis.sismember("workers:explore:in", "x-test"):
            break
        await asyncio.sleep(0.01)
    assert await redis.sismember("workers:explore:in", "x-test")
    assert not await redis.smembers("workers:ready:in")  # never in the session pool
    await redis.delete("worker:x-test")  # expired: the ready heartbeat re-adds it
    await redis.srem("workers:explore:in", "x-test")
    for _ in range(200):
        if await redis.sismember("workers:explore:in", "x-test"):
            break
        await asyncio.sleep(0.01)
    assert await redis.sismember("workers:explore:in", "x-test")
    worker.request_stop()
    assert await asyncio.wait_for(task, 5) == 0
    assert not await redis.sismember("workers:explore:in", "x-test") and bus.closed


async def test_explore_worker_exits_1_when_the_broker_is_down() -> None:
    worker, _, _, _ = make_worker(CoreApi(), bus=FakeExploreBus(fail=True))
    assert await worker.run() == 1


# ---------------------------------------------------------------- job API and reporter


async def test_job_api_send_retries_server_errors_and_stops_on_refusal() -> None:
    calls: list[int] = []
    answers = iter([500, 503, 204])

    def handle(request: httpx.Request) -> httpx.Response:
        calls.append(1)
        return httpx.Response(next(answers))

    async with httpx.AsyncClient(transport=httpx.MockTransport(handle)) as http:
        api = JobApi(http, CORE, TOKEN, JOB)
        assert await api.send(make_update(JOB, "running")) is True
        assert len(calls) == 3

    async with httpx.AsyncClient(transport=httpx.MockTransport(lambda _: httpx.Response(409))) as http:
        assert await JobApi(http, CORE, TOKEN, JOB).send(make_update(JOB, "running")) is False

    def down(request: httpx.Request) -> httpx.Response:
        raise httpx.ConnectError("down")

    async with httpx.AsyncClient(transport=httpx.MockTransport(down)) as http:
        assert await JobApi(http, CORE, TOKEN, JOB).send(make_update(JOB, "running")) is False


@pytest.mark.parametrize(
    "response",
    [
        httpx.Response(200, content=b"not json"),
        httpx.Response(200, content=b"x" * (reporter_mod.MAX_JOB_BYTES + 1)),
        httpx.Response(401),
    ],
)
async def test_job_api_fetch_rejects_bad_answers(response: httpx.Response) -> None:
    async with httpx.AsyncClient(transport=httpx.MockTransport(lambda _: response)) as http:
        with pytest.raises(JobApiError) as error:
            await JobApi(http, CORE, TOKEN, JOB).fetch_job()
    assert TOKEN not in str(error.value)


async def test_job_api_network_errors_and_malformed_draft_answers() -> None:
    def down(request: httpx.Request) -> httpx.Response:
        raise httpx.ConnectError("down")

    async with httpx.AsyncClient(transport=httpx.MockTransport(down)) as http:
        api = JobApi(http, CORE, TOKEN, JOB)
        with pytest.raises(JobApiError, match="unreachable"):
            await api.fetch_job()
        with pytest.raises(JobApiError, match="unreachable"):
            await api.upload_draft({})
    malformed = httpx.MockTransport(lambda _: httpx.Response(201, json={"id": 1}))
    async with httpx.AsyncClient(transport=malformed) as http:
        with pytest.raises(JobApiError, match="malformed"):
            await JobApi(http, CORE, TOKEN, JOB).upload_draft({})


def test_make_update_maps_progress_and_bounds_the_error() -> None:
    update = make_update(
        JOB, "failed", ExploreProgress(status="summarizing", pages_visited=5, max_pages=9), error="E" * 900
    )
    assert update.status == c.ExploreJobStatus.failed
    assert update.progress is not None and update.progress.pages_visited == 5
    assert update.error is not None and len(update.error) == 500
    assert make_update(JOB, "running").progress is None


async def test_progress_reporter_posts_changes_and_keepalives_but_not_final_snapshots() -> None:
    sent: list[c.ExploreJobUpdate] = []

    class Api:
        job_id = JOB

        async def send(self, update: c.ExploreJobUpdate) -> bool:
            sent.append(update)
            return True

    now = [0.0]
    reporter = ProgressReporter(Api(), keepalive_s=30.0, clock=lambda: now[0])  # type: ignore[arg-type]
    assert not await reporter.tick()  # nothing yet
    reporter.sink(ExploreProgress(pages_visited=1))
    assert await reporter.tick() and not await reporter.tick()  # unchanged: nothing
    now[0] = 31.0
    assert await reporter.tick()  # keepalive
    reporter.sink(ExploreProgress(status="summarizing", pages_visited=2))
    assert await reporter.tick()
    assert sent[-1].status == c.ExploreJobStatus.running
    reporter.sink(ExploreProgress(status="succeeded", pages_visited=3))
    assert not await reporter.tick()  # the final update carries the result instead
    assert reporter.posted == 3 and reporter.latest is not None


# ---------------------------------------------------------------- screens, registry, bus


async def test_screens_go_to_the_object_store_under_the_job_prefix(tmp_path: Path) -> None:
    store = FakeObjectStore()
    screens = ObjectStoreScreens(store, TENANT, JOB)
    ref = await screens.save("0123abcd.jpg", b"x")
    assert ref == f"tenants/{TENANT}/explore/{JOB}/screens/0123abcd.jpg"
    store.fail = True
    assert await screens.save("0123abce.jpg", b"x") is None
    assert (screens.uploaded, screens.failed) == (1, 1)
    with pytest.raises(ValueError, match="invalid screenshot name"):
        await screens.save("../escape.jpg", b"x")
    local = LocalScreens(tmp_path)
    assert await local.save("a1.jpg", b"y") == "screens/a1.jpg"
    assert (tmp_path / "screens" / "a1.jpg").read_bytes() == b"y"


async def test_local_screens_report_a_write_failure(tmp_path: Path) -> None:
    blocker = tmp_path / "blocked"
    blocker.write_text("a file where the folder should be", encoding="utf-8")
    assert await LocalScreens(blocker).save("a1.jpg", b"y") is None


async def test_registry_explore_pool_key_and_unknown_pool() -> None:
    redis = fakeredis.FakeAsyncRedis()
    registry = WorkerRegistry(redis, "x-1", "eu", pool=EXPLORE_POOL)
    assert registry.ready_key == "workers:explore:eu"
    await registry.mark_ready()
    assert await redis.sismember("workers:explore:eu", "x-1")
    with pytest.raises(ValueError, match="unknown worker pool"):
        WorkerRegistry(redis, "x-1", "eu", pool="other")


def test_parse_explore_assignment() -> None:
    good = assignment().model_dump_json().encode()
    parsed = parse_explore_assignment(good)
    assert parsed is not None and parsed.job_id == JOB
    assert parse_explore_assignment(b"{}") is None
    assert parse_explore_assignment(b"x" * (64 * 1024 + 1)) is None
