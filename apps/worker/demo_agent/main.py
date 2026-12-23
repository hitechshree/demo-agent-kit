"""Worker entry point: connect, warm up, register as ready, serve one AssignSession, exit (hard rule 6).

Exit code 0 after a served (or never assigned) session, 1 on failure; compose restarts the container
(`restart: always`) and the Orchestrator never reuses a worker id. The health file is touched by the
heartbeat.
"""

from __future__ import annotations

import asyncio
import contextlib
import functools
import signal
import sys
import tempfile
from pathlib import Path

import httpx
import structlog

from demo_agent.browser.egress import PrivateAddressGuard, proxy_required
from demo_agent.browser.runtime import BrowserRuntime, ChromiumHost
from demo_agent.config import WorkerSettings
from demo_agent.contracts.models import AssignSession, SessionChannel
from demo_agent.explore.worker import ExploreWorker, ExploreWorkerDeps
from demo_agent.health import HEARTBEAT_FILE
from demo_agent.knowledge.deck_client import HttpDeckClient
from demo_agent.meeting.addressed import LlmAddressedClassifier
from demo_agent.meeting.participants import CoreApiParticipantSink
from demo_agent.meeting.transport_ws import Speaker, WsMeetingTransport
from demo_agent.providers.llm import build_provider_from_settings
from demo_agent.providers.object_store import FileObjectStore, MinioObjectStore, ObjectStore
from demo_agent.providers.secrets import build_secret_store
from demo_agent.session.context import SessionContext
from demo_agent.session.costs import DEFAULT_PRICES_FILE, PriceTable, load_prices
from demo_agent.session.lifecycle import Worker, WorkerDeps
from demo_agent.session.live import LiveKitRunner
from demo_agent.session.live_factory import VoiceModels, agent_starter
from demo_agent.session.meeting_runner import MeetingParts, MeetingRunner, RoomRunner, meeting_persona
from demo_agent.session.recovery import IdleTracker
from demo_agent.session.registry import EXPLORE_POOL, WorkerRegistry, new_worker_id
from demo_agent.session.storage_state import StateCipher, StorageStateCache
from demo_agent.telemetry.metrics import configure_metrics
from demo_agent.tools.present_slides import SlidePresenter

log = structlog.get_logger(__name__)

HEARTBEAT_INTERVAL_S = 5.0
DEV_ENVIRONMENTS = frozenset({"local", "dev", "test"})


async def heartbeat_forever(
    interval_s: float = HEARTBEAT_INTERVAL_S, *, iterations: int | None = None
) -> None:
    """Touch the heartbeat file every ``interval_s`` seconds (``iterations`` bounds the loop for tests)."""
    count = 0
    while iterations is None or count < iterations:
        try:
            await asyncio.to_thread(HEARTBEAT_FILE.touch)
        except OSError as exc:  # keep trying: the container health check reports it
            log.warning("worker.health_file_failed", reason=type(exc).__name__)
        count += 1
        await asyncio.sleep(interval_s)


def object_store(settings: WorkerSettings) -> ObjectStore:
    if settings.object_store_endpoint:
        if (
            not settings.object_store_endpoint.startswith("https://")
            and settings.environment not in DEV_ENVIRONMENTS
        ):
            raise RuntimeError("OBJECT_STORE_ENDPOINT must use https outside local, dev and test")
        return MinioObjectStore(
            settings.object_store_endpoint,
            settings.object_store_key.get_secret_value(),
            settings.object_store_secret.get_secret_value(),
        )
    if settings.environment not in DEV_ENVIRONMENTS:
        raise RuntimeError("OBJECT_STORE_ENDPOINT is required outside local, dev and test")
    return FileObjectStore(settings.object_store_path)


def prices(settings: WorkerSettings) -> PriceTable | None:
    path = settings.prices_file if settings.prices_file.is_file() else DEFAULT_PRICES_FILE
    try:
        return load_prices(path)
    except (OSError, ValueError) as exc:
        log.warning("prices.unavailable", reason=type(exc).__name__)
        return None


def build_worker(settings: WorkerSettings) -> Worker:  # pragma: no cover - wiring of real clients
    import redis.asyncio as redis_asyncio

    from demo_agent.session.bus import RabbitBus

    secrets = build_secret_store(settings.secret_store_kind, settings.secret_store_path, settings.environment)
    redis = redis_asyncio.from_url(settings.redis_url)
    bus = RabbitBus(settings.rabbitmq_url.get_secret_value())
    state_key = settings.worker_state_key.get_secret_value()
    cipher = StateCipher(state_key) if state_key else None
    worker_id = settings.worker_id or new_worker_id()
    export = configure_metrics(worker_id, settings.region)

    async def flush_metrics() -> None:
        await asyncio.to_thread(export.shutdown)

    async def connect() -> None:
        await bus.connect()
        await redis.ping()

    def runner(assignment: AssignSession, context: SessionContext) -> LiveKitRunner | MeetingRunner:
        limits = assignment.limits
        meeting = assignment.channel is SessionChannel.meeting and assignment.meeting is not None
        room = LiveKitRunner(
            assignment.livekit.url,
            assignment.livekit.agent_token,
            context.app.viewport_width,
            context.app.viewport_height,
            settings.video_fps_meeting if meeting else settings.video_fps_widget,
            idle=IdleTracker(min(settings.idle_prompt_s, limits.idle_seconds), limits.idle_seconds),
            agent_starter=starter,
        )
        if not meeting:
            return room
        return MeetingRunner(room, assignment, context, meeting_parts(assignment, context))

    def meeting_parts(assignment: AssignSession, context: SessionContext) -> MeetingParts:
        assert assignment.meeting is not None
        meeting = assignment.meeting
        token = assignment.worker_token or ""
        persona = meeting_persona(meeting, context)

        def transport(speaker: Speaker) -> WsMeetingTransport:
            # Assumption (ADR 0038): the relay reports the bot's own participant under its meeting_bot_id.
            return WsMeetingTransport(
                meeting.transport_ws_url, token, str(meeting.meeting_bot_id), speaker=speaker
            )

        def presenter(room: RoomRunner) -> SlidePresenter:
            return SlidePresenter(HttpDeckClient(http, settings.core_api_url, token), room)

        return MeetingParts(
            transport=transport,
            presenter=presenter,
            participants=CoreApiParticipantSink(http, settings.core_api_url, token),
            classifier=LlmAddressedClassifier(meeting_llm, settings.llm_fast_model, persona.name),
            subscribe_commands=bus.listen_for_meeting_commands,
        )

    http = httpx.AsyncClient(follow_redirects=False)
    voice_models = VoiceModels(settings)
    starter = agent_starter(settings, http, voice_models)
    meeting_llm = build_provider_from_settings(settings)  # the addressed-check classifier (fast model)
    return Worker(
        WorkerDeps(
            bus=bus,
            registry=WorkerRegistry(redis, worker_id, settings.region),
            host=ChromiumHost(proxy_server=settings.egress_proxy_url),
            runtime_factory=functools.partial(
                BrowserRuntime,
                private_guard=PrivateAddressGuard() if settings.block_private_networks else None,
            ),
            runner_factory=runner,
            secrets=secrets,
            http=http,
            store=object_store(settings),
            core_api_url=settings.core_api_url,
            connect=connect,
            cache=StorageStateCache(redis, cipher) if cipher else None,
            cipher=cipher,
            prices=prices(settings),
            warmups=(voice_models.warm,),
            record_dir=Path(tempfile.mkdtemp(prefix="demo-recording-")),
            build_sha=settings.build_sha,
            allow_private_hooks=settings.environment in DEV_ENVIRONMENTS,
            egress_proxy_url=settings.egress_proxy_url,
            egress_proxy_required=proxy_required(settings.environment),
            closers=(http.aclose, redis.aclose, flush_metrics),
        )
    )


async def run_worker(worker: Worker) -> int:  # pragma: no cover - process wiring
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGTERM, signal.SIGINT):
        with contextlib.suppress(NotImplementedError, RuntimeError):
            loop.add_signal_handler(sig, worker.request_stop)
    health = asyncio.create_task(heartbeat_forever())
    try:
        return await worker.run()
    finally:
        health.cancel()


def build_explore_worker(settings: WorkerSettings) -> ExploreWorker:  # pragma: no cover - real clients
    """`MODE=explore`: one job from the explore pool (ADR 0043)."""
    import redis.asyncio as redis_asyncio

    from demo_agent.providers.llm import build_provider
    from demo_agent.session.bus import RabbitBus

    secrets = build_secret_store(settings.secret_store_kind, settings.secret_store_path, settings.environment)
    redis = redis_asyncio.from_url(settings.redis_url)
    bus = RabbitBus(settings.rabbitmq_url.get_secret_value())
    worker_id = settings.worker_id or new_worker_id("x")

    async def connect() -> None:
        await bus.connect()
        await redis.ping()

    http = httpx.AsyncClient(follow_redirects=False)
    llm = (
        build_provider(settings.ollama_base_url, settings.openai_api_key.get_secret_value())
        if settings.explore_use_llm
        else None
    )
    return ExploreWorker(
        ExploreWorkerDeps(
            bus=bus,
            registry=WorkerRegistry(redis, worker_id, settings.region, pool=EXPLORE_POOL),
            http=http,
            store=object_store(settings),
            secrets=secrets,
            core_api_url=settings.core_api_url,
            connect=connect,
            llm=llm,
            fast_model=settings.llm_fast_model,
            strong_model=settings.llm_strong_model,
            out_dir=settings.explore_out_dir,
            closers=(http.aclose, redis.aclose),
        )
    )


async def run_explore_worker(worker: ExploreWorker) -> int:  # pragma: no cover - process wiring
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGTERM, signal.SIGINT):
        with contextlib.suppress(NotImplementedError, RuntimeError):
            loop.add_signal_handler(sig, worker.request_stop)
    health = asyncio.create_task(heartbeat_forever())
    try:
        return await worker.run()
    finally:
        health.cancel()


def main() -> None:  # pragma: no cover - process entry
    settings = WorkerSettings()
    if settings.mode == "explore":  # explorer (04-worker.md section 15): same image
        if settings.explore_job_file is not None:  # one job file, no pool (ADR 0031)
            from demo_agent.explore.__main__ import run_from_settings

            sys.exit(run_from_settings(settings))
        sys.exit(asyncio.run(run_explore_worker(build_explore_worker(settings))))
    sys.exit(asyncio.run(run_worker(build_worker(settings))))


if __name__ == "__main__":
    main()
