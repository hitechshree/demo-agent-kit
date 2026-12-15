from __future__ import annotations

import asyncio
import json
import time
import wave
from collections.abc import AsyncIterator
from fractions import Fraction
from pathlib import Path
from types import SimpleNamespace
from typing import Any, ClassVar

import av
import numpy as np
import pytest
from aiohttp import WSMsgType
from aiohttp.test_utils import TestClient, TestServer
from livekit import rtc

from demo_agent.agent.loop import StepRecord, TurnResult
from demo_agent.contracts import ErrorCode, ToolResult
from demo_agent.spikes import demo_record as dr
from demo_agent.spikes import demo_server as ds

# ---------------------------------------------------------------- audio


def test_resample_changes_length_and_keeps_level() -> None:
    pcm = np.full(240, 1000, dtype=np.int16).tobytes()
    out = ds._resample(pcm, 24_000, 16_000)
    assert len(out) == 160 and np.allclose(out, 1000)
    assert len(ds._resample(pcm, 16_000, 16_000)) == 240
    assert len(ds._resample(b"", 24_000, 16_000)) == 0


def test_recorder_places_runs_by_time_and_clips(tmp_path: Path) -> None:
    rec = ds.AudioRecorder(rate=1000)
    assert len(rec.mix()) == 0
    loud = np.full(10, 30_000, dtype=np.int16).tobytes()
    rec.add(loud, 1000, at=rec.t0 + 0.005, source="agent")  # samples 5..14
    rec.add(loud, 1000, at=rec.t0 + 0.010, source="buyer")  # other source overlaps 10..19: summed, clipped
    rec.add(np.full(2, 7, dtype=np.int16).tobytes(), 2000, at=rec.t0 - 1, source="x")  # before t0: at 0
    mixed = rec.mix()
    assert len(mixed) == 20 and mixed[0] == 7 and mixed[5] == 30_000 and mixed[12] == 32_767
    rec.write_wav(tmp_path / "a" / "x.wav")
    with wave.open(str(tmp_path / "a" / "x.wav")) as w:
        assert (w.getframerate(), w.getnframes()) == (1000, 20)


def test_recorder_queues_a_burst_from_one_source_instead_of_overlapping() -> None:
    rec = ds.AudioRecorder(rate=1000)
    chunk = np.full(10, 100, dtype=np.int16).tobytes()
    for _ in range(3):  # three 10 ms chunks arriving at the same instant (after a stall)
        rec.add(chunk, 1000, at=rec.t0 + 0.5)
    rec.add(chunk, 1000, at=rec.t0 + 2.0)  # after a real gap: a new run at its own time
    assert len(rec.runs) == 2 and len(rec.runs[0].pcm) == 60
    mixed = rec.mix()
    assert mixed[500:530].tolist() == [100] * 30 and mixed[2000] == 100


def test_recorder_resamples_a_run_as_one_piece() -> None:
    rec = ds.AudioRecorder(rate=16_000)
    tone = (np.sin(np.arange(24_000) * 2 * np.pi * 440 / 24_000) * 10_000).astype(np.int16)
    for i in range(0, len(tone), 480):  # 20 ms chunks at 24 kHz
        rec.add(tone[i : i + 480].tobytes(), 24_000, at=rec.t0 + i / 24_000)
    mixed = rec.mix().astype(np.float64)
    assert len(rec.runs) == 1 and abs(len(mixed) - 16_000) <= 1
    expected = np.sin(np.arange(len(mixed)) * 2 * np.pi * 440 / 16_000) * 10_000
    assert np.max(np.abs(mixed - expected)) < 300  # no clicks at chunk boundaries


# ---------------------------------------------------------------- mux


def _webm(path: Path, seconds: float, fps: int = 10, first_pts: int = 0) -> None:
    with av.open(str(path), "w") as out:
        stream = out.add_stream("libvpx", rate=fps)
        ctx = stream.codec_context
        ctx.width, ctx.height, ctx.pix_fmt = 66, 48, "yuv420p"
        for i in range(int(seconds * fps)):
            img = np.full((48, 66, 3), i * 10 % 255, dtype=np.uint8)
            frame = av.VideoFrame.from_ndarray(img, format="rgb24")
            frame.pts, frame.time_base = first_pts + i, Fraction(1, fps)
            out.mux(stream.encode(frame))
        out.mux(stream.encode(None))


def test_mux_writes_h264_and_aac_trimmed_to_the_video(tmp_path: Path) -> None:
    _webm(tmp_path / "v.webm", 2.0)
    audio = (np.sin(np.arange(16_000 * 3) / 10) * 8000).astype(np.int16)  # longer than the video
    seconds = dr.mux(tmp_path / "v.webm", audio, 16_000, 0.5, tmp_path / "out" / "demo.mp4")
    assert 1.7 <= seconds <= 2.0
    with av.open(str(tmp_path / "out" / "demo.mp4")) as f:
        names = sorted(s.codec_context.name for s in f.streams if s.codec_context is not None)
        assert names == ["aac", "h264"]
        assert f.streams.video[0].codec_context.width == 66


def test_mux_starts_the_video_at_its_first_frame(tmp_path: Path) -> None:
    _webm(tmp_path / "v.webm", 1.0, first_pts=30)  # first frame at 3 s
    audio = np.zeros(16_000 * 2, dtype=np.int16)
    seconds = dr.mux(tmp_path / "v.webm", audio, 16_000, 0.0, tmp_path / "demo.mp4")
    assert seconds <= 1.0
    with av.open(str(tmp_path / "demo.mp4")) as f:
        video = f.streams.video[0]
        assert video.start_time is not None and video.time_base is not None
        assert float(video.start_time * video.time_base) < 0.2


# ---------------------------------------------------------------- session pieces


class Outbox:
    def __init__(self) -> None:
        self.sent: list[bytes | str] = []

    async def __call__(self, message: bytes | str) -> None:
        self.sent.append(message)

    def json(self) -> list[dict[str, Any]]:
        return [json.loads(m) for m in self.sent if isinstance(m, str)]


def session(record: bool = False) -> tuple[ds.DemoSession, Outbox]:
    out = Outbox()
    shared = ds.Shared(vad_model=None, turn_detection=None, provider=None, secrets=None)  # type: ignore[arg-type]
    return ds.DemoSession(out, shared, ds.DemoSettings(record=record)), out


async def settle() -> None:
    for _ in range(5):
        await asyncio.sleep(0)


async def test_typed_text_interrupts_and_asks_for_a_reply() -> None:
    s, out = session()
    calls: list[Any] = []
    s.voice = SimpleNamespace(  # type: ignore[assignment]
        session=SimpleNamespace(
            interrupt=lambda: calls.append("interrupt"),
            generate_reply=lambda user_input: calls.append(user_input),
        )
    )
    for raw in ("not json", "[]", json.dumps({"type": "other"}), json.dumps({"type": "text", "text": "  "})):
        s.on_text(raw)
    s.on_text(json.dumps({"type": "text", "text": "x" * 600}))
    await settle()
    assert calls == ["interrupt", "x" * ds.MAX_TEXT_CHARS]
    assert out.json() == [{"type": "caption", "role": "buyer", "text": "x" * 500, "final": True}]


async def test_text_before_voice_is_ready_is_ignored() -> None:
    s, out = session()
    s.on_text(json.dumps({"type": "text", "text": "hi"}))
    await settle()
    assert out.sent == []


async def test_mic_audio_feeds_the_microphone_and_the_recording() -> None:
    s, _ = session(record=True)
    s.on_mic(np.ones(320, dtype=np.int16).tobytes())
    assert s.mic.buffered_s == 0.02
    assert s.recorder is not None and len(s.recorder.runs) == 1 and "buyer" in s.recorder._last


async def test_agent_audio_and_barge_in_are_forwarded() -> None:
    s, out = session(record=True)
    frame = rtc.AudioFrame(np.ones(480, dtype=np.int16).tobytes(), 24_000, 1, 480)
    s._agent_audio(frame, 24_000)
    s._cleared()
    await settle()
    assert out.sent[0] == bytes([ds.KIND_AUDIO]) + bytes(frame.data)
    assert json.loads(out.sent[1]) == {"type": "clear"}
    assert s.recorder is not None and s.recorder.runs[0].rate == 24_000


class FakeCast:
    def __init__(self, frames: list[bytes], gap: float) -> None:
        self.frames, self.gap = frames, gap
        self.started = self.stopped = False

    async def start(self) -> None:
        self.started = True

    async def stop(self) -> None:
        self.stopped = True

    async def jpeg_frames(self) -> AsyncIterator[tuple[bytes, float]]:
        for f in self.frames:
            yield f, 0.0
            await asyncio.sleep(self.gap)


async def test_screen_frames_are_throttled() -> None:
    s, out = session()
    cast = FakeCast([b"a", b"b", b"c"], gap=0.0)
    s._cast = cast  # type: ignore[assignment]
    await s._stream_screen()
    await settle()
    assert out.sent == [bytes([ds.KIND_FRAME]) + b"a"]  # b and c arrived within 1/SCREEN_FPS
    slow = FakeCast([b"a", b"b"], gap=1 / ds.SCREEN_FPS + 0.02)
    s._cast = slow  # type: ignore[assignment]
    out.sent.clear()
    await s._stream_screen()
    await settle()
    assert len(out.sent) == 2
    await s.close()


async def test_screen_frames_are_skipped_while_the_page_is_behind() -> None:
    s, _ = session()
    s._cast = FakeCast([b"a"], gap=0.0)  # type: ignore[assignment]
    s._out = asyncio.Queue()
    for _ in range(ds.SCREEN_SKIP_AT):
        s._out.put_nowait("queued")
    await s._stream_screen()
    assert all(m != bytes([ds.KIND_FRAME]) + b"a" for m in list(s._out._queue))  # type: ignore[attr-defined]


async def test_a_failing_screencast_tells_the_page_and_keeps_the_session() -> None:
    s, out = session()

    class Broken(FakeCast):
        async def start(self) -> None:
            raise RuntimeError("cdp gone")

    s._cast = Broken([], 0)  # type: ignore[assignment]
    await s._stream_screen()
    await settle()
    assert out.json()[0]["type"] == "error" and not s.closed
    await s.close()


async def test_a_page_that_stops_reading_is_disconnected_once() -> None:
    calls: list[str] = []
    stall = asyncio.Event()

    async def never(_message: bytes | str) -> None:
        await stall.wait()

    shared = ds.Shared(vad_model=None, turn_detection=None, provider=None, secrets=None)  # type: ignore[arg-type]
    s = ds.DemoSession(never, shared, ds.DemoSettings(), on_overflow=lambda: calls.append("close"))
    for _ in range(ds.OUT_QUEUE + 5):
        s.post(b"x")
    assert s.overflowed and calls == ["close"]
    await s.close()
    s.post(b"after close")  # ignored, no error
    assert s.backlog <= ds.OUT_QUEUE


async def test_close_is_safe_before_anything_started_and_cancels_tasks() -> None:
    s, _ = session()
    s._spawn(asyncio.sleep(10))
    cast = FakeCast([], 0)
    s._cast = cast  # type: ignore[assignment]
    await s.close()
    assert cast.stopped and not s._tasks and s.closed
    s._spawn(asyncio.sleep(10))  # after close: not started
    assert not s._tasks


async def test_close_runs_every_step_when_some_fail_or_hang(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(ds, "CLOSE_STEP_S", 0.05)
    s, _ = session()
    done: list[str] = []

    async def fails() -> None:
        done.append("speaker")
        raise RuntimeError("x")

    async def hangs() -> None:
        done.append("voice")
        await asyncio.sleep(10)

    async def ok(name: str) -> None:
        done.append(name)

    s._cast = FakeCast([], 0)  # type: ignore[assignment]
    s.speaker = SimpleNamespace(aclose=fails)  # type: ignore[assignment]
    s.voice = SimpleNamespace(session=SimpleNamespace(aclose=hangs))  # type: ignore[assignment]
    s.bridge = SimpleNamespace(cancel=lambda: ok("agent"))  # type: ignore[assignment]
    s.runtime = SimpleNamespace(close=lambda: ok("browser"))  # type: ignore[assignment]
    await asyncio.wait_for(s.close(), 2)
    assert done == ["speaker", "voice", "agent", "browser"]


async def test_failed_background_task_is_logged_not_raised() -> None:
    s, _ = session()

    async def boom() -> None:
        raise RuntimeError("x")

    s._spawn(boom())
    await settle()
    assert not s._tasks


# ---------------------------------------------------------------- server


class FakeSession:
    instances: ClassVar[list[FakeSession]] = []

    def __init__(self, send: Any, shared: Any, settings: Any, on_overflow: Any = None) -> None:
        self.send = send
        self.mic: list[bytes] = []
        self.text: list[str] = []
        self.closed = False
        self.fail = getattr(settings, "fail", False)
        FakeSession.instances.append(self)

    async def start(self) -> None:
        if self.fail:
            raise RuntimeError("browser did not start")
        await self.send(json.dumps({"type": "hello"}))

    def on_mic(self, pcm: bytes) -> None:
        self.mic.append(pcm)

    def on_text(self, raw: str) -> None:
        if raw == "boom":
            raise RuntimeError("bad message")
        self.text.append(raw)

    async def close(self) -> None:
        self.closed = True


@pytest.fixture
def fake_session(monkeypatch: pytest.MonkeyPatch) -> type[FakeSession]:
    FakeSession.instances = []
    monkeypatch.setattr(ds, "DemoSession", FakeSession)
    return FakeSession


async def client_for(settings: Any) -> TestClient[Any, Any]:
    server = ds.DemoServer(None, settings, port=0)  # type: ignore[arg-type]
    client = TestClient(TestServer(server.app))
    await client.start_server()
    server.port = client.port or 0  # the Origin check compares against the real port
    client.demo = server  # type: ignore[attr-defined]
    return client


async def test_page_is_served(fake_session: type[FakeSession]) -> None:
    client = await client_for(ds.DemoSettings())
    try:
        resp = await client.get("/")
        assert resp.status == 200 and "window.demo" in await resp.text()
        assert resp.headers["Cache-Control"] == "no-store"
    finally:
        await client.close()


async def test_websocket_rejects_other_origins(fake_session: type[FakeSession]) -> None:
    client = await client_for(ds.DemoSettings())
    try:
        resp = await client.get("/ws", headers={"Origin": "https://evil.example"})
        assert resp.status == 403
        resp = await client.get("/ws")  # no Origin at all
        assert resp.status == 403
    finally:
        await client.close()


async def test_websocket_session_flow_and_single_session(fake_session: type[FakeSession]) -> None:
    client = await client_for(ds.DemoSettings())
    origin = {"Origin": f"http://127.0.0.1:{client.port}"}
    try:
        ws = await client.ws_connect("/ws", headers=origin)
        assert json.loads((await ws.receive()).data) == {"type": "hello"}
        await ws.send_bytes(b"\x01\x02")
        await ws.send_str("boom")  # a failing message is logged; the session goes on
        await ws.send_str('{"type": "text", "text": "hi"}')
        second = await client.ws_connect("/ws", headers={"Origin": f"http://localhost:{client.port}"})
        msg = await second.receive()
        assert msg.type == WSMsgType.CLOSE and msg.data == 4409
        await ws.close()
        for _ in range(50):
            if not client.demo.busy:  # type: ignore[attr-defined]
                break
            await asyncio.sleep(0.02)
        first = fake_session.instances[0]
        assert first.mic == [b"\x01\x02"] and first.text == ['{"type": "text", "text": "hi"}']
        assert first.closed and not client.demo.busy  # type: ignore[attr-defined]
    finally:
        await client.close()


async def test_websocket_reports_a_failed_start(fake_session: type[FakeSession]) -> None:
    client = await client_for(SimpleNamespace(fail=True))
    try:
        ws = await client.ws_connect("/ws", headers={"Origin": f"http://127.0.0.1:{client.port}"})
        msg = json.loads((await ws.receive()).data)
        assert msg == {"type": "error", "message": "The demo session failed to start."}
        assert (await ws.receive()).type in (WSMsgType.CLOSE, WSMsgType.CLOSED)
        assert fake_session.instances[0].closed
    finally:
        await client.close()


# ---------------------------------------------------------------- recorder script


class FakePage:
    """`window.demo.state` follows a scripted list of agent states, one per poll."""

    def __init__(self, states: list[str]) -> None:
        self.states = states
        self.said: list[str] = []
        self.connected = True
        self.error: str | None = None

    async def evaluate(self, script: str, arg: Any = None) -> Any:
        if "window.demo.say" in script:
            self.said.append(arg)
            self.states = ["speaking", "listening"]  # the agent answers each line
            return self.connected
        agent = self.states.pop(0) if len(self.states) > 1 else self.states[0]
        return {"agent": agent, "captions": [], "frames": 3, "guardrail": 0, "connected": self.connected,
                "error": self.error}  # fmt: skip


@pytest.fixture
def fast_polls(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(dr, "LISTEN_POLL_S", 0.001)
    monkeypatch.setattr(dr, "SETTLE_S", 0.005)


async def test_wait_listening_needs_activity_then_quiet(fast_polls: None) -> None:
    page: Any = FakePage(["listening", "thinking", "speaking", "listening"])
    assert await dr.wait_listening(page, 1.0, since_active=True)
    thinking: Any = FakePage(["thinking"])
    listening: Any = FakePage(["listening"])
    assert not await dr.wait_listening(thinking, 0.05, since_active=True)
    assert await dr.wait_listening(listening, 1.0, since_active=False)
    no_speech: Any = FakePage(["thinking", "listening"])  # a refused or tool-only turn
    assert await dr.wait_listening(no_speech, 1.0, since_active=True)


async def test_wait_listening_stops_on_error_or_disconnect(fast_polls: None) -> None:
    errored: Any = FakePage(["thinking"])
    errored.error = "failed"
    assert not await asyncio.wait_for(dr.wait_listening(errored, 30, since_active=True), 1)
    dropped: Any = FakePage(["thinking"])

    async def drop() -> None:
        await asyncio.sleep(0.01)
        dropped.connected = False

    task = asyncio.ensure_future(drop())
    assert not await asyncio.wait_for(dr.wait_listening(dropped, 30, since_active=True), 1)
    await task


async def test_play_script_stops_when_the_page_is_gone(
    fast_polls: None, monkeypatch: pytest.MonkeyPatch
) -> None:
    monkeypatch.setattr(dr, "BUYER_LINES", ("one", "two"))
    page: Any = FakePage(["listening"])
    page.connected = False
    log = dr.RunLog(model="m", started="now")
    await dr.play_script(page, [b"", b""], log, time.monotonic(), 1.0, max_s=60)
    assert [(line.text, line.answered) for line in log.lines] == [("one", False)]


async def test_play_script_says_each_line_and_logs(fast_polls: None, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(dr, "BUYER_LINES", ("one", "two"))
    page: Any = FakePage(["listening"])
    log = dr.RunLog(model="m", started="now")
    await dr.play_script(page, [b"\0\0", b"\0\0"], log, time.monotonic(), 1.0, max_s=60)
    assert len(page.said) == 2 and [line.text for line in log.lines] == ["one", "two"]
    assert all(line.answered for line in log.lines)
    late = dr.RunLog(model="m", started="now")
    await dr.play_script(page, [b"", b""], late, time.monotonic() - 100, 1.0, max_s=60)
    assert late.lines == []  # past max_s: no new lines


def test_turn_summary() -> None:
    ok = ToolResult(ok=True, message="m", page_changed=True, error_code=None, duration_ms=1)
    refused = ToolResult(
        ok=False, message="no", page_changed=False, error_code=ErrorCode.FORBIDDEN, duration_ms=1
    )
    steps = (StepRecord("click", {}, ok, "m"), StepRecord("click", {}, refused, "m"))
    result = TurnResult(
        speech=("Opening.", "Done."), steps=steps, llm_calls=3, input_tokens=1, output_tokens=1,
        wall_ms=4_560,
        escalated=False, hit_step_limit=False,
    )  # fmt: skip
    summary = dr.turn_summary("show me", result)
    assert summary["steps"] == [
        {"tool": "click", "ok": True, "error_code": None},
        {"tool": "click", "ok": False, "error_code": "FORBIDDEN"},
    ]
    assert summary["wall_s"] == 4.6 and summary["speech"] == ["Opening.", "Done."]
