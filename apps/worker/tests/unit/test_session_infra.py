"""Task 1.5 infrastructure: ids, states, redaction, event batching, stores, cache, reset, registry, bus."""

from __future__ import annotations

import asyncio
import json
from datetime import UTC, datetime
from pathlib import Path
from typing import Any
from uuid import UUID, uuid4

import fakeredis
import httpx
import pytest
import respx

from demo_agent.contracts.models import EventActor, SessionEventBatch, SessionEventType
from demo_agent.providers.object_store import (
    FakeObjectStore,
    FileObjectStore,
    ObjectStoreError,
    artefact_key,
)
from demo_agent.providers.secrets import LoginCredential
from demo_agent.session import events as events_module
from demo_agent.session.bus import FakeBus, parse_assignment
from demo_agent.session.events import MAX_BATCH, EventBatcher
from demo_agent.session.ids import uuid7
from demo_agent.session.registry import WorkerRegistry, new_worker_id
from demo_agent.session.reset import ResetFailedError, reset_sandbox
from demo_agent.session.state import IllegalTransitionError, Phase, StateMachine
from demo_agent.session.storage_state import StateCipher, StorageStateCache
from demo_agent.telemetry.redact import mask_email, mask_phone, redact

KEY = "k" * 40
TENANT = UUID("0193c6a0-0000-7000-8000-000000000001")
SESSION = UUID("0193c6f2-0000-7000-8000-000000000002")


# ----- ids and state -----


def test_uuid7_is_version_7_and_time_ordered() -> None:
    first, second = uuid7(now_ms=1_000), uuid7(now_ms=2_000)
    assert first.version == 7 and second.version == 7
    assert first.variant == "specified in RFC 4122"
    assert first < second


def test_state_machine_follows_section_1() -> None:
    sm = StateMachine()
    for phase in (Phase.WARMING, Phase.READY, Phase.ASSIGNED, Phase.LIVE, Phase.ENDING, Phase.EXITED):
        sm.go(phase)
    assert sm.exit_code == 0
    assert sm.history[0] is Phase.STARTING and sm.history[-1] is Phase.EXITED


@pytest.mark.parametrize(
    ("path", "bad"),
    [((), Phase.LIVE), ((Phase.WARMING, Phase.READY, Phase.ASSIGNED, Phase.LIVE), Phase.FAILED)],
)
def test_state_machine_rejects_illegal_transitions(path: tuple[Phase, ...], bad: Phase) -> None:
    sm = StateMachine()
    for phase in path:
        sm.go(phase)
    with pytest.raises(IllegalTransitionError):
        sm.go(bad)


def test_failed_exits_with_code_1() -> None:
    sm = StateMachine()
    sm.go(Phase.FAILED)
    assert sm.exit_code == 1


# ----- redaction (hard rule 12) -----


def test_mask_email_and_phone() -> None:
    assert mask_email("write to jane.doe@acme.com now") == "write to j***@acme.com now"
    assert mask_phone("call +91 98765 43210") == "call +** ***** ***10"
    assert mask_phone("order 12345") == "order 12345"


def test_redact_masks_nested_values_and_secret_keys() -> None:
    value = {
        "text": "I am sam@x.io",
        "password": "hunter2",
        "nested": [{"api_key": "abc", "note": "+1 555 123 4567"}],
        "n": 3,
    }
    out = redact(value)
    assert out == {
        "text": "I am s***@x.io",
        "password": "[redacted]",
        "nested": [{"api_key": "[redacted]", "note": "+* *** *** **67"}],
        "n": 3,
    }


def test_redact_bounds_depth() -> None:
    deep: dict[str, object] = {}
    cursor = deep
    for _ in range(12):
        child: dict[str, object] = {}
        cursor["x"] = child
        cursor = child
    assert "[truncated]" in json.dumps(redact(deep))


# ----- event batching -----


def _batcher(bus: FakeBus, interval_s: float = 60.0) -> EventBatcher:
    return EventBatcher(SESSION, TENANT, bus.publish_events, interval_s=interval_s)


async def test_batcher_flushes_on_close_with_redacted_payloads() -> None:
    bus = FakeBus()
    batcher = _batcher(bus)
    batcher.start()
    batcher.record(
        SessionEventType.utterance_final, EventActor.visitor, {"text": "mail me at bo@x.com"}, turn_id="t_1"
    )
    await batcher.close()
    assert len(bus.batches) == 1
    batch = bus.batches[0]
    assert batch.session_id == SESSION and batch.tenant_id == TENANT
    assert batch.events[0].payload == {"text": "mail me at b***@x.com"}
    assert batcher.published == 1 and len(batcher.events) == 1


async def test_batcher_publishes_full_batches_without_waiting_for_the_timer() -> None:
    bus = FakeBus()
    batcher = _batcher(bus)
    batcher.start()
    for i in range(MAX_BATCH + 5):
        batcher.record(SessionEventType.tool_call, EventActor.agent, {"i": i})
    for _ in range(50):
        if bus.batches:
            break
        await asyncio.sleep(0.01)
    assert len(bus.batches[0].events) == MAX_BATCH
    await batcher.close()
    assert sum(len(b.events) for b in bus.batches) == MAX_BATCH + 5


async def test_batcher_flushes_on_its_interval() -> None:
    bus = FakeBus()
    batcher = _batcher(bus, interval_s=0.02)
    batcher.start()
    batcher.record(SessionEventType.session_started, EventActor.system, {})
    for _ in range(50):
        if bus.batches:
            break
        await asyncio.sleep(0.01)
    assert bus.batches
    await batcher.close()


async def test_batcher_keeps_events_when_publishing_fails(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(events_module, "RETRY_DELAY_S", 0.0)
    bus = FakeBus(fail_publish=True)
    batcher = _batcher(bus)
    batcher.record(SessionEventType.error, EventActor.system, {"code": "X"})
    assert await batcher.flush() is False
    bus.fail_publish = False
    assert await batcher.flush() is True
    assert len(bus.batches) == 1


async def test_batcher_drops_oldest_beyond_pending_limit(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(events_module, "MAX_PENDING", 3)
    batcher = _batcher(FakeBus())
    for i in range(5):
        batcher.record(SessionEventType.tool_call, EventActor.agent, {"i": i})
    assert batcher.dropped == 2


def test_batcher_ignores_negative_latency() -> None:
    event = _batcher(FakeBus()).record(SessionEventType.turn_latency, EventActor.system, {}, latency_ms=-5)
    assert event.latency_ms is None


async def test_batch_serialises_to_the_contract() -> None:
    bus = FakeBus()
    batcher = _batcher(bus)
    batcher.record(SessionEventType.tool_result, EventActor.agent, {"ok": True}, latency_ms=12)
    await batcher.close()
    round_trip = SessionEventBatch.model_validate_json(bus.batches[0].model_dump_json())
    assert round_trip.events[0].type is SessionEventType.tool_result


# ----- object store -----


def test_artefact_key_layout_and_name_check() -> None:
    assert (
        artefact_key(TENANT, SESSION, "transcript.json")
        == f"tenants/{TENANT}/sessions/{SESSION}/transcript.json"
    )
    with pytest.raises(ValueError, match="invalid artefact name"):
        artefact_key(TENANT, SESSION, "../x")


async def test_file_store_writes_under_root_and_refuses_escapes(tmp_path: Path) -> None:
    store = FileObjectStore(tmp_path)
    key = artefact_key(TENANT, SESSION, "a.json")
    assert await store.put_bytes(key, b"{}", "application/json") == key
    assert (tmp_path / "sessions" / key).read_bytes() == b"{}"
    source = tmp_path / "video.webm"
    source.write_bytes(b"vid")
    await store.put_file(artefact_key(TENANT, SESSION, "v.webm"), source, "video/webm")
    with pytest.raises(ObjectStoreError):
        await store.put_bytes("../../outside.txt", b"x", "text/plain")


async def test_fake_store_failure_and_files(tmp_path: Path) -> None:
    store = FakeObjectStore()
    path = tmp_path / "f"
    path.write_bytes(b"1")
    assert await store.put_file("k", path, "x") == "k"
    store.fail = True
    with pytest.raises(ObjectStoreError):
        await store.put_bytes("k2", b"", "x")


# ----- storage-state cache -----


def _cache() -> tuple[StorageStateCache, fakeredis.FakeAsyncRedis, StateCipher]:
    redis = fakeredis.FakeAsyncRedis()
    cipher = StateCipher(KEY)
    return StorageStateCache(redis, cipher), redis, cipher


async def test_storage_state_round_trip_is_encrypted_with_ttl() -> None:
    cache, redis, cipher = _cache()
    app = uuid4()
    version = cipher.credential_version("ref", LoginCredential("u", "p"))
    state = {"cookies": [{"name": "sid", "value": "secret-cookie"}], "origins": []}
    assert await cache.save(app, version, state)
    raw = await redis.get(cache.key(app, version))
    assert raw is not None and b"secret-cookie" not in raw
    assert 0 < await redis.ttl(cache.key(app, version)) <= 6 * 3600
    assert await cache.load(app, version) == state


async def test_storage_state_bound_to_its_key() -> None:
    cache, redis, _ = _cache()
    app, other = uuid4(), uuid4()
    await cache.save(app, "v1", {"cookies": []})
    sealed = await redis.get(cache.key(app, "v1"))
    assert sealed is not None
    await redis.set(cache.key(other, "v1"), sealed)
    assert await cache.load(other, "v1") is None
    assert await redis.get(cache.key(other, "v1")) is None  # unreadable entries are removed


async def test_storage_state_missing_and_oversized() -> None:
    cache, _, _ = _cache()
    assert await cache.load(uuid4(), "v") is None
    assert not await cache.save(uuid4(), "v", {"blob": "x" * (3 * 1024 * 1024)})


async def test_storage_state_survives_redis_errors() -> None:
    class Broken:
        async def get(self, name: object) -> bytes:
            raise ConnectionError

        async def set(self, name: object, value: object, ex: object = None) -> None:
            raise ConnectionError

        async def delete(self, *names: object) -> None:
            raise ConnectionError

    cache = StorageStateCache(Broken(), StateCipher(KEY))
    assert await cache.load(uuid4(), "v") is None
    assert not await cache.save(uuid4(), "v", {})
    await cache.forget(uuid4(), "v")


def test_credential_version_changes_with_the_password_and_hides_it() -> None:
    cipher = StateCipher(KEY)
    a = cipher.credential_version("ref", LoginCredential("u", "one"))
    b = cipher.credential_version("ref", LoginCredential("u", "two"))
    assert a != b and "one" not in a and len(a) == 24


def test_state_key_must_be_long_enough() -> None:
    with pytest.raises(ValueError, match="at least"):
        StateCipher("short")


# ----- sandbox reset -----


@respx.mock
async def test_reset_http_hook_ok_and_failures() -> None:
    async with httpx.AsyncClient() as client:
        respx.post("http://app/__reset").mock(return_value=httpx.Response(204))
        assert (
            await reset_sandbox("http_hook", "http://app/__reset", client, allow_private=True) == "http_hook"
        )
        respx.post("http://app/bad").mock(return_value=httpx.Response(500))
        with pytest.raises(ResetFailedError, match="500"):
            await reset_sandbox("http_hook", "http://app/bad", client, allow_private=True)
        respx.post("http://app/down").mock(side_effect=httpx.ConnectError("x"))
        with pytest.raises(ResetFailedError, match="unreachable"):
            await reset_sandbox("http_hook", "http://app/down", client, allow_private=True)
        with pytest.raises(ResetFailedError, match="not configured"):
            await reset_sandbox("http_hook", None, client)
        assert await reset_sandbox("none", None, client) == "none"
        assert await reset_sandbox("playbook", None, client) == "skipped"


@pytest.mark.parametrize(
    ("url", "reason"),
    [
        ("http://hooks.example.com/reset", "https"),
        ("https://127.0.0.1/reset", "non-public"),
        ("https://169.254.169.254/latest", "non-public"),
        ("https://10.0.0.5/reset", "non-public"),
        ("https://[::1]/reset", "non-public"),
        ("https://user:pw@hooks.example.com/reset", "not valid"),
        ("ftp://hooks.example.com/reset", "not valid"),
    ],
)
async def test_reset_hook_targets_are_checked_outside_dev(url: str, reason: str) -> None:
    async with httpx.AsyncClient() as client:
        with pytest.raises(ResetFailedError, match=reason):
            await reset_sandbox("http_hook", url, client)


async def test_reset_hook_host_that_resolves_privately_is_refused(monkeypatch: pytest.MonkeyPatch) -> None:
    from demo_agent.session import reset as reset_module

    async def private(host: str, port: int) -> list[Any]:
        import ipaddress

        return [ipaddress.ip_address("93.184.216.34"), ipaddress.ip_address("10.1.2.3")]

    monkeypatch.setattr(reset_module, "_resolve", private)
    async with httpx.AsyncClient() as client:
        with pytest.raises(ResetFailedError, match="non-public"):
            await reset_sandbox("http_hook", "https://hooks.example.com/reset", client)


@respx.mock
async def test_reset_hook_is_called_on_the_checked_address(monkeypatch: pytest.MonkeyPatch) -> None:
    import ipaddress

    from demo_agent.session import reset as reset_module

    async def public(host: str, port: int) -> list[Any]:
        return [ipaddress.ip_address("93.184.216.34")]

    monkeypatch.setattr(reset_module, "_resolve", public)
    route = respx.post("https://93.184.216.34/reset?x=1").mock(return_value=httpx.Response(204))
    async with httpx.AsyncClient() as client:
        assert await reset_sandbox("http_hook", "https://hooks.example.com/reset?x=1", client) == "http_hook"
    request = route.calls.last.request
    assert request.headers["host"] == "hooks.example.com"
    assert request.extensions["sni_hostname"] == "hooks.example.com"


async def test_unresolvable_reset_hook_fails(monkeypatch: pytest.MonkeyPatch) -> None:
    from demo_agent.session import reset as reset_module

    async def missing(host: str, port: int) -> list[Any]:
        raise OSError("no such host")

    monkeypatch.setattr(reset_module, "_resolve", missing)
    async with httpx.AsyncClient() as client:
        with pytest.raises(ResetFailedError, match="does not resolve"):
            await reset_sandbox("http_hook", "https://nowhere.example/reset", client)


# ----- registry -----


async def test_registry_sets_heartbeat_key_before_joining_the_pool() -> None:
    redis = fakeredis.FakeAsyncRedis()
    registry = WorkerRegistry(redis, "w-abc", "in")
    await registry.mark_ready()
    assert await redis.get("worker:w-abc") == b"ready"
    assert await redis.ttl("worker:w-abc") <= 15
    assert await redis.smembers("workers:ready:in") == {b"w-abc"}
    # A heartbeat after the Orchestrator popped the worker must not put it back in the pool.
    assert await redis.spop("workers:ready:in") == b"w-abc"
    await registry.refresh_ready()
    assert await redis.smembers("workers:ready:in") == set()
    # If Redis lost the key (restart or expiry), the heartbeat re-offers the worker.
    await redis.delete("worker:w-abc")
    await registry.refresh_ready()
    assert await redis.smembers("workers:ready:in") == {b"w-abc"}
    await registry.mark_busy("s1")
    assert await redis.get("worker:w-abc") == b"busy:s1"
    await registry.remove()
    assert await redis.smembers("workers:ready:in") == set()
    assert await redis.get("worker:w-abc") is None


def test_worker_ids_are_fresh_and_valid() -> None:
    a, b = new_worker_id(), new_worker_id()
    assert a != b and a.startswith("w-")
    with pytest.raises(ValueError):
        WorkerRegistry(fakeredis.FakeAsyncRedis(), "Bad_ID", "in")
    with pytest.raises(ValueError):
        new_worker_id("UPPER")


# ----- bus -----


def test_parse_assignment_rejects_bad_and_oversized(assignment_json: bytes) -> None:
    assert parse_assignment(assignment_json) is not None
    assert parse_assignment(b"{}") is None
    assert parse_assignment(b"x" * 70_000) is None


async def test_fake_bus_records_and_fails() -> None:
    bus = FakeBus()
    queue = await bus.listen_for_assignment("w-1")
    assert bus.listening == "w-1" and queue.empty()
    await bus.stop_listening()
    assert bus.listening is None
    bus.fail_publish = True
    with pytest.raises(ConnectionError):
        await bus.publish_events(
            SessionEventBatch(
                message_id=uuid7(),
                sent_at=datetime.now(UTC),
                schema_version=1,
                session_id=SESSION,
                tenant_id=TENANT,
                events=[],
            )
        )
    await bus.close()
    assert bus.closed


# ----- entry-point helpers and the MinIO adapter -----


def test_object_store_choice_and_prices(tmp_path: Path) -> None:
    from demo_agent.config import WorkerSettings
    from demo_agent.main import object_store, prices
    from demo_agent.providers.object_store import MinioObjectStore

    local = WorkerSettings(environment="local", object_store_endpoint="", object_store_path=tmp_path)
    assert isinstance(object_store(local), FileObjectStore)
    with pytest.raises(RuntimeError, match="OBJECT_STORE_ENDPOINT"):
        object_store(WorkerSettings(environment="prod", object_store_endpoint=""))
    remote = WorkerSettings(
        object_store_endpoint="http://minio:9000", object_store_key="k", object_store_secret="s"
    )
    assert isinstance(object_store(remote), MinioObjectStore)
    assert prices(WorkerSettings(prices_file=tmp_path / "missing.yaml")) is not None
    broken = tmp_path / "bad.yaml"
    broken.write_text("nope: 1", encoding="utf-8")
    assert prices(WorkerSettings(prices_file=broken)) is None


async def test_minio_adapter_uploads_and_hides_errors(tmp_path: Path) -> None:
    from demo_agent.providers.object_store import MinioObjectStore

    calls: list[tuple[str, ...]] = []

    class Client:
        fail = False

        def put_object(self, bucket: str, key: str, data: object, length: int, content_type: str) -> None:
            if self.fail:
                raise OSError("access key leaked? no")
            calls.append(("put", bucket, key, content_type))

        def fput_object(self, bucket: str, key: str, path: str, content_type: str) -> None:
            if self.fail:
                raise OSError("x")
            calls.append(("fput", bucket, key, content_type))

    store = MinioObjectStore("https://minio.example:9000", "key", "secret")
    client = Client()
    store._client = client  # type: ignore[assignment]
    assert await store.put_bytes("k", b"1", "text/plain") == "k"
    file = tmp_path / "f"
    file.write_bytes(b"1")
    assert await store.put_file("k2", file, "video/webm") == "k2"
    assert calls == [("put", "sessions", "k", "text/plain"), ("fput", "sessions", "k2", "video/webm")]
    client.fail = True
    with pytest.raises(ObjectStoreError, match="OSError"):
        await store.put_bytes("k", b"", "x")
    with pytest.raises(ObjectStoreError):
        await store.put_file("k", file, "x")
    with pytest.raises(ValueError, match="no host"):
        MinioObjectStore("http://", "k", "s")


# ----- review fixes: redaction precision and batcher robustness -----


def test_redaction_keeps_dates_counts_and_ids_but_masks_secrets() -> None:
    from demo_agent.telemetry.redact import redact

    out = redact(
        {
            "input_tokens": 1200,
            "bypass": "yes",
            "access_token": "abc",
            "text": "Order 123456789 on 2026-12-15 10:30, call +91 98765 43210",
            "url": "https://app.test/cb?code=secret123&page=2",
            "auth": "Bearer abc.def.ghi",
            "jwt": "eyJhbGciOi.eyJzdWIiOi.sig",
        }
    )
    assert out["input_tokens"] == 1200 and out["bypass"] == "yes"
    assert out["access_token"] == "[redacted]"
    assert "123456789" in out["text"] and "2026-12-15" in out["text"]
    assert out["text"].endswith("call +** ***** ***10")
    assert "secret123" not in out["url"] and "page=2" in out["url"]
    assert out["auth"] == "Bearer [redacted]"
    assert out["jwt"] == "[redacted-jwt]"


async def test_overflow_during_a_retrying_publish_keeps_newer_events() -> None:
    from demo_agent.session import events as events_module

    sent: list[int] = []
    gate = asyncio.Event()

    async def publish(batch: Any) -> None:
        await gate.wait()
        sent.append(len(batch.events))

    batcher = EventBatcher(uuid4(), uuid4(), publish, interval_s=60)
    for _ in range(3):
        batcher.record(SessionEventType.utterance_final, EventActor.visitor, {})
    flushing = asyncio.create_task(batcher.flush())
    await asyncio.sleep(0)
    newer = batcher.record(SessionEventType.utterance_final, EventActor.visitor, {})
    gate.set()
    assert await flushing
    assert sent == [3]
    assert [e.event_id for e in batcher._pending] == [newer.event_id]
    assert events_module.MAX_BATCH >= 3
